using StudyLock.Core.Models;
using StudyLock.Core.Protocol;
using StudyLock.Core.Srs;
using StudyLock.Engine.Storage;

namespace StudyLock.Engine.Guard;

public sealed partial class GuardEngine
{
    private const string MetaCompletedSession = "session.done_id";
    private const string DailyPlanPrefix = "study.daily_plan.";

    // 预览只使用词数，实际会话才按设置抽词并保存计划。
    private DailyWordPlan BuildDailyWordPlanLocked(DeckRecord deck, int targetWords, DateTimeOffset now,
        StudyOrder studyOrder = StudyOrder.Sequential)
    {
        var day = ScheduleMath.DayKey(now);
        var states = _store.GetCardStates(deck.Id);
        var available = deck.Cards.Select(card => card.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previousJson = _store.GetMeta(DailyPlanPrefix + deck.Id);
        DailyWordPlan? previous = null;
        if (!string.IsNullOrEmpty(previousJson)
            && JsonDefaults.TryDeserialize<DailyWordPlan>(previousJson, out var saved) && saved?.Day == day)
        {
            previous = saved;
        }

        var reviews = previous is not null
            ? previous.ReviewCardIds.Where(available.Contains).ToList()
            : deck.Cards.Where(card => states.TryGetValue(card.Id, out var state) && EbbinghausScheduler.IsDueToday(state, now))
                .Select(card => card.Id).ToList();
        var newWords = previous?.NewCardIds.Where(available.Contains).ToList() ?? [];
        var remaining = targetWords - newWords.Count;
        if (remaining > 0)
        {
            var planned = newWords.Concat(reviews).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = deck.Cards
                .Where(card => !states.ContainsKey(card.Id) && !planned.Contains(card.Id))
                .Select(card => card.Id);
            newWords.AddRange(SelectNewWords(candidates, remaining, studyOrder));
        }

        return new DailyWordPlan(day, newWords, reviews);
    }

    private static List<string> SelectNewWords(IEnumerable<string> candidates, int count, StudyOrder studyOrder)
    {
        if (studyOrder == StudyOrder.Shuffled)
        {
            var pool = candidates.ToArray();
            Random.Shared.Shuffle(pool);
            candidates = pool;
        }

        return candidates.Take(count).ToList();
    }

    private const int MaxExtraWords = 500;

    private string? ExtraStudyBlockedReasonLocked(DateTimeOffset now)
    {
        if (_store.GetMeta(MetaDoneDay) != ScheduleMath.DayKey(now))
        {
            return "完成今日任务后，可以加练新词。";
        }

        return InMaintenanceNow(now) ? "维护期间暂停加练，维护结束后可以开始。" : null;
    }

    private DateTimeOffset? GetExtraHardEndLocked(StudySession session)
        => !UsesManualForcedModeLocked() && session.Contract.HardLockEndUtc is { } end ? HardLockEndLocked() ?? end : null;

    private IEnumerable<string> UnseenWordIdsLocked(DeckRecord deck)
    {
        var states = _store.GetCardStates(deck.Id);
        return deck.Cards.Where(card => !states.ContainsKey(card.Id)).Select(card => card.Id);
    }

    private StudySession CreateExtraStudyLocked(int count, DateTimeOffset now)
    {
        if (ExtraStudyBlockedReasonLocked(now) is { } reason)
        {
            throw new GuardException("extra_unavailable", reason);
        }

        if (count is < 1 or > MaxExtraWords)
        {
            throw new GuardException("extra_invalid_count", $"加练词数须为 1 至 {MaxExtraWords} 的整数。");
        }

        var (contract, deck) = BuildPlannedContractLocked(now);
        var words = SelectNewWords(UnseenWordIdsLocked(deck), count, _options.StudyOrder);
        if (words.Count < count)
        {
            throw new GuardException("extra_not_enough_words", $"「{deck.Name}」还剩 {words.Count} 个新词可加练。");
        }

        var scheduledEnd = HardLockEndLocked();
        var extraEnd = _store.GetMeta(MetaAutoArm) != "0" && scheduledEnd > now ? scheduledEnd : null;
        return new StudySession
        {
            StartedUtc = now,
            Contract = contract with
            {
                Target = ContractTarget.MasteryWords,
                TargetWords = count,
                RequiredStudyMinutes = 0,
                HardLockEndUtc = extraEnd,
            },
            DeckId = deck.Id,
            DeckName = deck.Name,
            IsExtraStudy = true,
            StudyWithoutLock = !IsModeEnabledLocked(now),
            StudyOrder = _options.StudyOrder,
            WordPlan = new DailyWordPlan(ScheduleMath.DayKey(now), words, []),
            RemainingMs = contract.MaxDurationMinutes * 60_000L,
        };
    }

    private (StudySession Session, DailyWordPlan Plan)? FindTodayReviewLocked(DateTimeOffset now)
    {
        var day = ScheduleMath.DayKey(now);
        if (_store.GetMeta(MetaDoneDay) != day)
        {
            return null;
        }

        var sessionId = _store.GetMeta(MetaCompletedSession);
        var completed = string.IsNullOrEmpty(sessionId) ? null : _store.GetSession(sessionId);
        if (completed is { IsExtraStudy: true } || completed?.EndedUtc is not { } ended || ScheduleMath.DayKey(ended) != day || completed.Status != SessionStatus.Completed)
        {
            completed = _store.ListSessions(100).FirstOrDefault(session => !session.IsDailyReview && !session.IsExtraStudy
                && session.Status == SessionStatus.Completed && session.EndedUtc is { } at && ScheduleMath.DayKey(at) == day);
        }

        if (completed is null || FindDeckLocked(completed.DeckId) is not { } deck)
        {
            return null;
        }

        var available = deck.Cards.Select(card => card.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var source = completed.WordPlan;
        var newWords = source?.NewCardIds.Where(available.Contains).ToList() ?? [];
        var reviews = source is not null
            ? source.ReviewCardIds.Where(available.Contains).ToList()
            : _store.GetSessionCards(completed.Id.ToString("N")).Values
                .Where(card => card.LastCorrect is not null && available.Contains(card.CardId))
                .OrderBy(card => card.LastShownUtc).Take(completed.Contract.TargetWords).Select(card => card.CardId).ToList();
        return newWords.Count + reviews.Count == 0 ? null : (completed, new DailyWordPlan(day, newWords, reviews));
    }

    private StudySession CreateDailyReviewLocked(DateTimeOffset now)
    {
        var (source, plan) = FindTodayReviewLocked(now)
            ?? throw new GuardException("no_today_review", "完成今日任务后，可以复习同一组单词。");

        return new StudySession
        {
            StartedUtc = now,
            Contract = source.Contract with { HardLockEndUtc = null },
            DeckId = source.DeckId,
            DeckName = source.DeckName,
            TrainingMode = true,
            IsDailyReview = true,
            StudyOrder = _options.StudyOrder,
            WordPlan = plan,
            RemainingMs = source.Contract.MaxDurationMinutes * 60_000L,
        };
    }

    private static IEnumerable<VocabCard> CardsInStudyOrder(StudySession session, DeckRecord deck)
    {
        var cards = CardsInSession(session, deck);
        if (session.StudyOrder != StudyOrder.Shuffled)
        {
            return cards;
        }

        var shuffled = cards.ToArray();
        // 同一会话的顺序可重建，刷新或重新打开时仍沿用这一轮的顺序。
        var random = new Random(session.Id.GetHashCode());
        do
        {
            random.Shuffle(shuffled);
        }
        while (shuffled.Length > 1 && shuffled.SequenceEqual(cards));

        return shuffled;
    }

    private static IEnumerable<VocabCard> CardsInSession(StudySession session, DeckRecord deck)
    {
        if (session.WordPlan is null)
        {
            return deck.Cards;
        }

        var ids = session.WordPlan.NewCardIds.Concat(session.WordPlan.ReviewCardIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return deck.Cards.Where(card => ids.Contains(card.Id));
    }
}
