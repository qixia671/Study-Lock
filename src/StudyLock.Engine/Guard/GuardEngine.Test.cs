using System.Globalization;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;
using StudyLock.Engine.Storage;

namespace StudyLock.Engine.Guard;

/// <summary>
/// 严格测试：背完当天目标词数后的一次性验收考试。
/// 通过线至少 90%，超过契约允许的错题数立即失败；每题 20 秒，超时算错；
/// 每 5 题夹 1 道拼写题；答错的卡会回到"待复习"，复习好才能重考。
/// </summary>
public sealed partial class GuardEngine
{
    public const int TestSecondsPerQuestion = 20;

    private const int TestGraceSeconds = 3;

    // ------------------------------------------------------------------ 对外接口

    public TestStateDto TestState()
    {
        lock (_gate)
        {
            var session = _session;
            if (session is null || !session.IsOpen)
            {
                return new TestStateDto { Available = false, Reason = "当前没有进行中的学习会话。" };
            }

            return TestStateLocked(session, _clock.UtcNow);
        }
    }

    public TestStateDto StartTest(TestStartRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = RequireSession(request.SessionId);
            if (!session.IsOpen)
            {
                throw new GuardException("session_closed", "会话已经结束，不能开始测试。");
            }

            var deck = GetDeckOrThrowLocked(session);
            if (session.TestActive)
            {
                // 重新进入测试页（切走再回来、或关掉界面重开）：题目还停在原来那道，
                // 但服务端按旧的 TestQuestionUtc 算时间，用户一作答就会被判超时。
                // 从这里重新起算这一题的 20 秒。
                if (session.TestQuestionUtc is null ||
                    now - session.TestQuestionUtc.Value > TimeSpan.FromSeconds(TestSecondsPerQuestion + TestGraceSeconds))
                {
                    session.TestQuestionUtc = now;
                    SaveSessionLocked(session);
                }

                return TestStateLocked(session, now);
            }

            var state = TestStateLocked(session, now);

            if (state.WrongToReview > 0)
            {
                throw new GuardException("review_required", $"先复习上次答错的 {state.WrongToReview} 个词，再重新测试。");
            }

            if (!state.Available)
            {
                throw new GuardException("test_not_ready", state.Reason ?? "还不能开始测试。");
            }

            var plan = BuildTestPlanLocked(session, deck);
            session.TestActive = true;
            session.TestPassed = false;
            session.TestAttempts++;
            session.TestStartedUtc = now;
            session.TestIndex = 0;
            session.TestCorrect = 0;
            session.TestWrong = 0;
            session.TestWrongCardIds = new List<string>();
            session.TestQuestionsJson = JsonDefaults.Serialize(plan);
            session.TestQuestionUtc = now;
            SaveSessionLocked(session);

            return TestStateLocked(session, now);
        }
    }

    public TestAnswerResult AnswerTest(TestAnswerRequest request)
    {
        lock (_gate)
        {
            var now = _clock.UtcNow;
            var session = RequireSession(request.SessionId);
            if (!session.IsOpen)
            {
                return new TestAnswerResult
                {
                    Accepted = false,
                    RejectedReason = "会话已经结束：" + SessionStatusText.Describe(session.Status),
                    SessionCompleted = session.Status == SessionStatus.Completed,
                    State = TestStateLocked(session, now),
                };
            }

            if (!session.TestActive || string.IsNullOrEmpty(session.TestQuestionsJson))
            {
                return new TestAnswerResult
                {
                    Accepted = false,
                    RejectedReason = "现在没有正在进行的测试。",
                    State = TestStateLocked(session, now),
                };
            }

            var plan = JsonDefaults.Deserialize<TestPlan>(session.TestQuestionsJson!);
            if (plan is null || session.TestIndex < 0 || session.TestIndex >= plan.Questions.Count)
            {
                session.TestActive = false;
                SaveSessionLocked(session);
                return new TestAnswerResult
                {
                    Accepted = false,
                    RejectedReason = "测试题目已失效，请重新开始。",
                    State = TestStateLocked(session, now),
                };
            }

            var question = plan.Questions[session.TestIndex];
            if (!string.Equals(question.Id, request.QuestionId, StringComparison.Ordinal))
            {
                return new TestAnswerResult
                {
                    Accepted = false,
                    RejectedReason = "题目已经翻页，这一题不再接受作答。",
                    State = TestStateLocked(session, now),
                };
            }

            var elapsed = session.TestQuestionUtc is { } issued ? now - issued : TimeSpan.Zero;
            var timedOut = elapsed > TimeSpan.FromSeconds(TestSecondsPerQuestion + TestGraceSeconds);

            var correct = !timedOut && IsTestAnswerCorrect(question, request);
            if (correct)
            {
                session.TestCorrect++;
            }
            else
            {
                session.TestWrong++;
                MarkWrongTestCardLocked(session, question.CardId, now);
            }

            var total = plan.Total;
            var finished = false;
            var passed = false;
            var failed = false;

            var passLine = session.Contract.RequiredCorrectAnswers(total);
            if (session.TestWrong > total - passLine)
            {
                // 错太多，立即失败：本轮结束，但会话不解锁。
                finished = true;
                failed = true;
                session.TestActive = false;
                session.TestQuestionsJson = null;
                session.TestQuestionUtc = null;
            }
            else
            {
                session.TestIndex++;
                session.TestQuestionUtc = now;
                if (session.TestIndex >= total)
                {
                    finished = true;
                    passed = session.TestCorrect >= passLine;
                    session.TestActive = false;
                    session.TestQuestionsJson = null;
                    session.TestQuestionUtc = null;
                    if (passed)
                    {
                        session.TestPassed = true;
                        if (session.Contract.RemainingStudySeconds(session.StudiedSeconds) == 0)
                        {
                            CompleteSessionLocked(session, now, "严格测试通过");
                        }
                    }
                    else
                    {
                        failed = true;
                    }
                }
            }

            SaveSessionLocked(session, new TestAnswerRecord(
                question.Id, session.DeckId, question.CardId, now, session.TestAttempts, correct));

            return new TestAnswerResult
            {
                Accepted = true,
                Correct = correct,
                TimedOut = timedOut,
                Expected = correct ? null : question.Answer,
                Finished = finished,
                Passed = passed,
                Failed = failed,
                SessionCompleted = session.Status == SessionStatus.Completed,
                State = TestStateLocked(session, now),
            };
        }
    }

    // ------------------------------------------------------------------ 状态与题目

    private TestStateDto TestStateLocked(StudySession session, DateTimeOffset now)
    {
        var deck = GetDeckOrThrowLocked(session);
        var state = new TestStateDto
        {
            SessionId = session.Id.ToString(),
            Passed = session.TestPassed,
            Attempted = session.TestAttempts > 0,
            StudySecondsRemaining = session.Contract.RemainingStudySeconds(session.StudiedSeconds),
        };

        if (session.Contract.Target != ContractTarget.MasteryWords)
        {
            state.Reason = "当前契约按学习时长计，不需要测试。";
            return state;
        }

        var required = RequiredWordCountLocked(session, deck);
        var sessionCards = _store.GetSessionCards(session.Id.ToString("N"));
        var introduced = sessionCards.Values.Count(c => c.Seen > 0);
        // "背完"按"这张卡至少答过一次"算；只展示出来、还没作答不能算背完，
        // 否则最后一张刚显示出来测试就开放了。
        var reviewed = sessionCards.Values.Count(c => c.LastCorrect is not null);
        state.Total = required;
        state.PassLine = session.Contract.RequiredCorrectAnswers(required);
        state.MaxWrong = required - state.PassLine;
        state.Introduced = introduced;
        state.Reviewed = reviewed;
        state.WrongToReview = session.TestWrongCardIds.Count(id =>
            !sessionCards.TryGetValue(id, out var sc) || sc.LastCorrect != true);

        // 本轮测试的实时计数：测试结束后也要保留（结果页要显示"答对 X / 30"，
        // 之前只在"测试进行中"分支里赋值，结果页永远显示 0）。
        // 用"答对 + 答错"而不是 TestIndex：后者只在没触发失败时自增，
        // 超时/提前失败那一题会漏掉。
        state.Answered = session.TestCorrect + session.TestWrong;
        state.Correct = session.TestCorrect;
        state.Wrong = session.TestWrong;

        if (session.TestActive && !string.IsNullOrEmpty(session.TestQuestionsJson))
        {
            var plan = JsonDefaults.Deserialize<TestPlan>(session.TestQuestionsJson!);
            if (plan is not null && session.TestIndex < plan.Questions.Count)
            {
                state.Available = true;
                state.PassLine = session.Contract.RequiredCorrectAnswers(plan.Total);
                state.MaxWrong = plan.Total - state.PassLine;
                state.Total = plan.Total;
                state.Current = ToQuestionDto(plan.Questions[session.TestIndex], session, now);
                state.RemainingSeconds = RemainingTestSeconds(session, now);
            }

            return state;
        }

        if (session.TestPassed)
        {
            state.Reason = "测试已通过，继续学习以补足有效时长。";
            return state;
        }

        if (required == 0)
        {
            state.Reason = "本轮已经没有可测试的词条。";
            return state;
        }

        if (reviewed < required)
        {
            state.Reason = $"还有 {required - reviewed} 个词没背完。";
            return state;
        }

        if (state.WrongToReview > 0)
        {
            state.Reason = $"先复习上次答错的 {state.WrongToReview} 个词，再重新测试。";
            return state;
        }

        state.Available = true;
        state.Answered = 0;
        state.Correct = 0;
        state.Wrong = 0;
        return state;
    }

    private static int RequiredWordCountLocked(StudySession session, DeckRecord deck) =>
        session.WordPlan is null
            ? Math.Max(1, Math.Min(session.Contract.TargetWords, deck.Cards.Count))
            : CardsInSession(session, deck).Count();

    private static int RemainingTestSeconds(StudySession session, DateTimeOffset now)
    {
        if (session.TestQuestionUtc is not { } issued)
        {
            return TestSecondsPerQuestion;
        }

        var left = TestSecondsPerQuestion - (now - issued).TotalSeconds;
        return left <= 0 ? 0 : (int)Math.Ceiling(left);
    }

    private TestQuestionDto ToQuestionDto(TestQuestion question, StudySession session, DateTimeOffset now) => new()
    {
        Id = question.Id,
        Index = session.TestIndex,
        Total = session.TestIndex + 1,
        Kind = question.Kind == TestQuestionKind.Spelling ? TestKinds.Spelling : TestKinds.Meaning,
        Prompt = question.Prompt,
        Phonetic = question.Phonetic,
        Options = new List<string>(question.Options),
        SecondsLeft = RemainingTestSeconds(session, now),
        SecondsPerQuestion = TestSecondsPerQuestion,
    };

    private TestPlan BuildTestPlanLocked(StudySession session, DeckRecord deck)
    {
        var sessionId = session.Id.ToString("N");
        var sessionCards = _store.GetSessionCards(sessionId);
        var required = RequiredWordCountLocked(session, deck);

        var pool = CardsInSession(session, deck)
            .Where(c => sessionCards.TryGetValue(c.Id, out var sc) && sc.Seen > 0)
            .OrderBy(c => sessionCards[c.Id].LastShownUtc ?? DateTimeOffset.MinValue)
            .Take(required)
            .ToList();

        // 兜底：词库里 Seen 标记不够（老数据/训练模式）时按词库顺序补齐。
        if (pool.Count < required)
        {
            foreach (var card in CardsInSession(session, deck))
            {
                if (pool.Contains(card))
                {
                    continue;
                }

                pool.Add(card);
                if (pool.Count >= required)
                {
                    break;
                }
            }
        }

        var isSpelling = _options.TestMode == TestQuestionKind.Spelling;
        IReadOnlyList<string> meanings = isSpelling ? [] : deck.Cards
            .Select(c => (c.Meaning ?? string.Empty).Trim())
            .Where(m => m.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var passLine = session.Contract.RequiredCorrectAnswers(pool.Count);
        var plan = new TestPlan
        {
            PassLine = passLine,
            MaxWrong = pool.Count - passLine,
        };

        foreach (var card in pool)
        {
            var question = new TestQuestion
            {
                Id = Guid.NewGuid().ToString("N"),
                CardId = card.Id,
                Prompt = isSpelling ? (card.Meaning ?? string.Empty).Trim() : card.Word,
                Phonetic = isSpelling ? null : card.Phonetic,
                Answer = isSpelling ? card.Word : (card.Meaning ?? string.Empty).Trim(),
                Kind = isSpelling ? TestQuestionKind.Spelling : TestQuestionKind.Meaning,
            };

            if (!isSpelling)
            {
                var correctMeaning = (card.Meaning ?? string.Empty).Trim();
                var options = new List<string> { correctMeaning };
                var candidates = meanings.Where(m => !string.Equals(m, correctMeaning, StringComparison.Ordinal))
                    .OrderBy(_ => Random.Shared.Next())
                    .Take(3)
                    .ToList();
                options.AddRange(candidates);
                while (options.Count < 4 && candidates.Count < 3)
                {
                    options.Add("以上都不是（" + options.Count.ToString(CultureInfo.InvariantCulture) + "）");
                    break;
                }

                for (var k = options.Count - 1; k > 0; k--)
                {
                    var j = Random.Shared.Next(k + 1);
                    (options[k], options[j]) = (options[j], options[k]);
                }

                question.Options = options;
                question.CorrectIndex = options.IndexOf(correctMeaning);
            }

            plan.Questions.Add(question);
        }

        return plan;
    }

    private void MarkWrongTestCardLocked(StudySession session, string cardId, DateTimeOffset now)
    {
        if (!session.TestWrongCardIds.Contains(cardId, StringComparer.OrdinalIgnoreCase))
        {
            session.TestWrongCardIds.Add(cardId);
        }

        var sessionId = session.Id.ToString("N");
        var cards = _store.GetSessionCards(sessionId);
        cards.TryGetValue(cardId, out var sc);
        sc ??= new SessionCardState { CardId = cardId };
        sc.LastCorrect = false;
        sc.Mastered = false;
        sc.Streak = 0;
        sc.LastShownUtc = now;
        _store.SaveSessionCard(sessionId, sc);
    }

    private static bool IsTestAnswerCorrect(TestQuestion question, TestAnswerRequest request)
    {
        if (question.Kind == TestQuestionKind.Spelling)
        {
            var given = (request.Spelling ?? string.Empty).Trim();
            return string.Equals(
                NormalizeSpelling(given),
                NormalizeSpelling(question.Answer),
                StringComparison.OrdinalIgnoreCase);
        }

        return request.OptionIndex >= 0
            && request.OptionIndex < question.Options.Count
            && request.OptionIndex == question.CorrectIndex;
    }

    private static string NormalizeSpelling(string value) =>
        new(value.Where(c => !char.IsWhiteSpace(c)).ToArray());
}