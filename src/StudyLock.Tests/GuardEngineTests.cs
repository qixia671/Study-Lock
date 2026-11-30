using StudyLock.Core.Config;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;
using StudyLock.Core.Security;
using StudyLock.Core.Srs;
using StudyLock.Core.Time;
using StudyLock.Engine.Guard;
using StudyLock.Engine.Security;
using StudyLock.Engine.Storage;

namespace StudyLock.Tests;

/// <summary>每个测试用一个独立的临时数据目录和手工时钟，不碰真实安装。</summary>
public sealed class GuardEngineFixture : IDisposable
{
    public string Root { get; }

    public AppPaths Paths { get; }

    public ManualClock Clock { get; }

    public GuardOptions Options { get; }

    public SqliteStore Store { get; }

    public GuardEngine Engine { get; }

    public GuardEngineFixture()
    {
        Root = Path.Combine(Path.GetTempPath(), "studylock-tests", Guid.NewGuid().ToString("N"));
        Paths = AppPaths.Resolve(Root);
        Paths.EnsureCreated();

        Clock = new ManualClock(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
        Options = new GuardOptions
        {
            // 测试里不拉起界面、也不让时间窗自动建会话。
            StartAppOnLock = false,
            AllowTrainingMode = true,
            RequireSignatureForEmergency = true,
        };

        Store = new SqliteStore(Paths);
        Engine = new GuardEngine(
            Paths,
            Options,
            Store,
            new PlainFileSecretStore(Paths.HmacKeyFile),
            Clock,
            logger: null,
            launcher: new NullAppLauncher());
        Engine.Start();
    }

    public void Arm(int days = 5) => Engine.SetLockArmed(new LockAdminRequest { Armed = true, Days = days });

    public StudySession Session() => Store.GetOpenSession() ?? throw new InvalidOperationException("没有进行中的会话");

    public void Dispose()
    {
        try
        {
            Engine.Dispose();
        }
        catch (Exception)
        {
            // 清理阶段的异常不影响测试结论。
        }

        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}

public class GuardEngineTests
{
    private static StartSessionRequest Request(int words = 4, bool training = false, int maxDuration = 30) => new()
    {
        Goal = ContractTarget.MasteryWords,
        TargetWords = words,
        MinAccuracy = 0.9,
        TargetMinutes = 5,
        MaxDurationMinutes = maxDuration,
        TrainingMode = training,
    };

    private static AnswerRequest Answer(SessionViewDto view, int quality = 5, int reactionMs = 900)
    {
        Assert.NotNull(view.Card);
        return new AnswerRequest
        {
            SessionId = view.Session.Id,
            CardId = view.Card!.Id,
            Quality = quality,
            ReactionMs = reactionMs,
        };
    }

    [Fact]
    public void LockedSessionRequiresArmedMode()
    {
        using var fixture = new GuardEngineFixture();

        var error = Assert.Throws<GuardException>(() => fixture.Engine.StartSession(Request()));
        Assert.Equal("not_armed", error.Code);
    }

    [Fact]
    public void TrainingSessionWorksWithoutArming()
    {
        using var fixture = new GuardEngineFixture();

        var view = fixture.Engine.StartSession(Request(training: true));

        Assert.True(view.Session.TrainingMode);
        Assert.False(view.IsLocked);
        Assert.NotNull(view.Card);
        Assert.NotEmpty(view.Card!.Word);
    }

    [Theory]
    [InlineData(TestQuestionKind.Meaning)]
    [InlineData(TestQuestionKind.Spelling)]
    public void TestModeIsSavedAndUsedForTheWholeTest(TestQuestionKind mode)
    {
        using var fixture = new GuardEngineFixture();
        Assert.Equal(TestQuestionKind.Meaning, fixture.Engine.Bootstrap().TestMode);
        var settings = new LearningSettingsDto { DailyWords = 5, TestMode = mode };
        Assert.Equal(mode, fixture.Engine.SetLearningSettings(settings).TestMode);
        Assert.Equal(mode, GuardOptions.LoadOrDefault(fixture.Paths).TestMode);

        // 旧版客户端发送其他学习设置时，已保存的题型仍然保留。
        Assert.Equal(mode, fixture.Engine.SetLearningSettings(new LearningSettingsDto { DailyWords = 5 }).TestMode);
        fixture.Arm();
        var view = fixture.Engine.StartSession(Request(words: 5));
        for (var i = 0; i < 15 && !view.Test.Available; i++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(fixture.Engine.Answer(Answer(view)).Accepted);
            view = fixture.Engine.View();
        }

        Assert.True(view.Test.Available, view.Test.Reason);
        var sessionId = view.Session.Id;
        var started = fixture.Engine.StartTest(new TestStartRequest { SessionId = sessionId });
        var plan = JsonDefaults.Deserialize<TestPlan>(fixture.Session().TestQuestionsJson!)!;
        Assert.Equal(5, plan.Total);
        Assert.All(plan.Questions, question =>
        {
            Assert.Equal(mode, question.Kind);
            if (mode == TestQuestionKind.Spelling)
            {
                Assert.Empty(question.Options);
                Assert.Null(question.Phonetic);
            }
            else
            {
                Assert.Equal(question.Answer, question.Options[question.CorrectIndex]);
            }
        });
        var dtoKind = mode == TestQuestionKind.Spelling ? TestKinds.Spelling : TestKinds.Meaning;
        Assert.Equal(dtoKind, started.Current!.Kind);

        settings.TestMode = mode == TestQuestionKind.Spelling ? TestQuestionKind.Meaning : TestQuestionKind.Spelling;
        fixture.Engine.SetLearningSettings(settings);
        Assert.Equal(settings.TestMode, fixture.Engine.Bootstrap().TestMode);

        foreach (var question in plan.Questions)
        {
            Assert.Equal(dtoKind, fixture.Engine.TestState().Current!.Kind);
            var result = fixture.Engine.AnswerTest(new TestAnswerRequest
            {
                SessionId = sessionId,
                QuestionId = question.Id,
                OptionIndex = mode == TestQuestionKind.Meaning ? question.CorrectIndex : -1,
                Spelling = mode == TestQuestionKind.Spelling ? question.Answer.ToUpperInvariant() : null,
            });
            Assert.True(result.Correct);
        }

        Assert.Equal(SessionStatus.Completed, fixture.Store.GetSession(sessionId)!.Status);
    }

    [Fact]
    public void LockedSessionCompletesOnlyAfterPassingStrictTest()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        var view = fixture.Engine.StartSession(Request(words: 4));
        var sessionId = view.Session.Id;
        Assert.True(view.Session.HardLockEndUtc is not null);

        // 背单词阶段：把 4 个词都过一遍，测试就开放了。
        for (var i = 0; i < 12 && !fixture.Engine.View().Test.Available; i++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(4));
            var result = fixture.Engine.Answer(Answer(view));
            Assert.True(result.Accepted, result.RejectedReason);
            Assert.False(result.SessionCompleted, "背单词阶段不应该直接完成契约");
            view = fixture.Engine.View();
        }

        var ready = fixture.Engine.View().Test;
        Assert.True(ready.Available, ready.Reason);
        Assert.Equal(4, ready.Total);
        Assert.Equal(4, ready.PassLine);

        // 全部答对 → 通过 → 会话完成。
        var started = fixture.Engine.StartTest(new TestStartRequest { SessionId = sessionId });
        Assert.NotNull(started.Current);

        var plan = JsonDefaults.Deserialize<TestPlan>(
            fixture.Store.GetSession(sessionId)!.TestQuestionsJson!)!;
        Assert.Equal(4, plan.Questions.Count);

        TestAnswerResult? last = null;
        foreach (var question in plan.Questions)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(3));
            last = fixture.Engine.AnswerTest(new TestAnswerRequest
            {
                SessionId = sessionId,
                QuestionId = question.Id,
                OptionIndex = question.Kind == TestQuestionKind.Spelling ? -1 : question.CorrectIndex,
                Spelling = question.Kind == TestQuestionKind.Spelling ? question.Answer : null,
                ElapsedMs = 1200,
            });
            Assert.True(last.Accepted, last.RejectedReason);
        }

        Assert.NotNull(last);
        Assert.True(last!.Passed);
        Assert.True(last.SessionCompleted);
        Assert.Equal(SessionStatus.Completed, fixture.Store.GetSession(sessionId)!.Status);
    }

    [Fact]
    public void CardCounterAdvancesByOnePerAnswer()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        var view = fixture.Engine.StartSession(Request(words: 4));

        // 会话一开始就把第一张卡展示出来了，所以"已引入"是 1，不是 0。
        Assert.Equal(1, view.Test.Introduced);

        var answered = 0;
        for (var i = 0; i < 3; i++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(4));
            var result = fixture.Engine.Answer(Answer(view));
            Assert.True(result.Accepted, result.RejectedReason);
            answered++;
            view = fixture.Engine.View();

            // 每答完一张只前进一张"新卡"，以前这里会一次 +2（答完的卡 + 下一张卡各加一次 Seen）。
            Assert.Equal(answered + 1, view.Test.Introduced);
        }
    }

    [Fact]
    public void ShuffledModeSamplesUnseenWordsAcrossTheDeckAndKeepsTheDailyPlan()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = BuiltInDeck.Id });
        fixture.Arm();
        var deck = fixture.Store.GetDeck(BuiltInDeck.Id)!;
        Assert.Equal(StudyOrder.Sequential, fixture.Engine.Bootstrap().StudyOrder);

        const int count = 12;
        var first = fixture.Engine.StartSession(Request(words: count));
        var firstWords = deck.Cards.Take(count).Select(card => card.Id).ToArray();

        var settings = new LearningSettingsDto { DailyWords = count, StudyOrder = StudyOrder.Shuffled };
        Assert.Equal(StudyOrder.Shuffled, fixture.Engine.SetLearningSettings(settings).StudyOrder);
        Assert.Equal(StudyOrder.Shuffled, GuardOptions.LoadOrDefault(fixture.Paths).StudyOrder);
        Assert.Equal(StudyOrder.Shuffled, fixture.Engine.SetLearningSettings(new LearningSettingsDto { DailyWords = count }).StudyOrder);
        Assert.Equal(StudyOrder.Shuffled, fixture.Engine.Bootstrap().StudyOrder);

        Assert.Equal(firstWords, StudyFirstPass(first));
        FinishWordSession(fixture, fixture.Engine.View());
        Assert.Equal(StudyOrder.Sequential, fixture.Store.GetSession(first.Session.Id)!.StudyOrder);

        var review = fixture.Engine.StartSession(new StartSessionRequest { RepeatDailyTask = true });
        VerifyShuffledRound(review, firstWords);
        FinishWordSession(fixture, fixture.Engine.View());

        var deckIds = deck.Cards.Select(card => card.Id).ToArray();
        var extra = fixture.Engine.StartSession(new StartSessionRequest { ExtraNewWords = count });
        var extraWords = fixture.Session().WordPlan!.NewCardIds.ToArray();
        AssertFullDeckSample(extraWords, deckIds.Except(firstWords));
        VerifyShuffledRound(extra, deckIds.Where(extraWords.Contains).ToArray());
        FinishWordSession(fixture, fixture.Engine.View());

        var tomorrow = fixture.Clock.UtcNow.ToLocalTime().Date.AddDays(1).AddHours(8);
        fixture.Clock.Advance(new DateTimeOffset(tomorrow) - fixture.Clock.UtcNow);
        fixture.Engine.Tick();

        var next = fixture.Engine.StartSession(Request(words: count));
        var tomorrowPlan = fixture.Session().WordPlan!;
        var learned = firstWords.Concat(extraWords).ToArray();
        Assert.Equal(new DailyWordCountsDto(count, learned.Length), next.Session.WordCounts);
        Assert.Equal(learned.Order(), tomorrowPlan.ReviewCardIds.Order());
        AssertFullDeckSample(tomorrowPlan.NewCardIds, deckIds.Except(learned));

        // 结束后当天重新开始，仍使用已经抽出的词单。
        fixture.Engine.SetLockArmed(new LockAdminRequest { Armed = false });
        fixture.Arm();
        var restarted = fixture.Engine.StartSession(Request(words: count));
        var restoredPlan = fixture.Session().WordPlan!;
        Assert.Equal(tomorrowPlan.NewCardIds.ToArray(), restoredPlan.NewCardIds.ToArray());
        Assert.Equal(tomorrowPlan.ReviewCardIds.ToArray(), restoredPlan.ReviewCardIds.ToArray());
        var tomorrowWords = restoredPlan.NewCardIds.Concat(restoredPlan.ReviewCardIds).ToHashSet();
        VerifyShuffledRound(restarted, deckIds.Where(tomorrowWords.Contains).ToArray());

        void AssertFullDeckSample(IReadOnlyCollection<string> sample, IEnumerable<string> candidates)
        {
            var eligible = candidates.ToArray();
            Assert.Equal(count, sample.Distinct().Count());
            Assert.All(sample, word => Assert.Contains(word, eligible));
            Assert.False(eligible.Take(count).Order().SequenceEqual(sample.Order()));
        }

        void VerifyShuffledRound(SessionViewDto round, string[] inDeckOrder)
        {
            var saved = fixture.Store.GetSession(round.Session.Id)!;
            Assert.Equal(StudyOrder.Shuffled, saved.StudyOrder);
            var actual = StudyFirstPass(round);
            Assert.False(inDeckOrder.SequenceEqual(actual));
            Assert.Equal(inDeckOrder.Order(), actual.Order());
        }

        string[] StudyFirstPass(SessionViewDto view)
        {
            var cards = new List<string>();
            for (var index = 0; index < view.Test.Total; index++)
            {
                Assert.NotNull(view.Card);
                Assert.Equal(view.Card.Id, fixture.Engine.View().Card!.Id);
                cards.Add(view.Card.Id);
                fixture.Clock.Advance(TimeSpan.FromSeconds(1));
                Assert.True(fixture.Engine.Answer(Answer(view)).Accepted);
                view = fixture.Engine.View();
            }

            return cards.ToArray();
        }
    }

    [Fact]
    public void ProgressListsOverdueAndTodaysWordsByDueDate()
    {
        using var fixture = new GuardEngineFixture();
        var deckInfo = fixture.Engine.Decks().Single(d => d.Id == BuiltInDeck.Id);
        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = deckInfo.Id });
        var deck = fixture.Store.GetDeck(deckInfo.Id)!;
        var today = fixture.Clock.UtcNow.ToLocalTime().Date;
        var dates = new[] { today.AddDays(-1), today.AddHours(23), today.AddDays(1) };
        for (var i = 0; i < dates.Length; i++)
        {
            var state = SrsState.New(deck.Cards[i].Id);
            state.DueUtc = new DateTimeOffset(dates[i]);
            fixture.Store.SaveCardState(deck.Id, state, fixture.Clock.UtcNow.AddDays(-2));
        }

        var stats = fixture.Engine.Stats();
        Assert.Equal(2, stats.DueTodayCount);
        Assert.Equal(new[] { deck.Cards[0].Word, deck.Cards[1].Word }, stats.DueToday.Select(word => word.Word));
        Assert.Equal(0, stats.RetestAnswered);
        Assert.Empty(stats.FrequentlyMissed);
    }

    [Fact]
    public void ADeckWithoutNewOrDueWordsDoesNotStartADailyTask()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        // 词库里的卡已经学过，本日没有新词，也还没到复习日。
        var deck = fixture.Engine.Decks().Single(d => d.Id == BuiltInDeck.Id);
        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = deck.Id });
        var now = fixture.Clock.UtcNow;
        foreach (var card in fixture.Store.GetDeck(deck.Id)!.Cards)
        {
            var state = SrsState.New(card.Id);
            state.Repetitions = 3;
            state.IntervalDays = 90;
            state.DueUtc = now.AddDays(90);
            fixture.Store.SaveCardState(deck.Id, state, now.AddDays(-100));
        }

        Assert.Equal(0, fixture.Engine.Bootstrap().WordCounts!.Total);
        var error = Assert.Throws<GuardException>(() => fixture.Engine.StartSession(Request(words: 3)));
        Assert.Equal("no_words_today", error.Code);
        Assert.False(fixture.Engine.Bootstrap().HasActiveSession);
    }

    [Fact]
    public void TomorrowAddsThirtyDueWordsAndOptionalReviewRepeatsTheSameCards()
    {
        using var fixture = new GuardEngineFixture();
        var blocked = Assert.Throws<GuardException>(() => fixture.Engine.StartSession(new StartSessionRequest { RepeatDailyTask = true }));
        Assert.Equal("no_today_review", blocked.Code);

        fixture.Arm();
        var first = fixture.Engine.StartSession(new StartSessionRequest { UseLearningDefaults = true });
        Assert.Equal(new DailyWordCountsDto(30, 0), first.Session.WordCounts);
        var original = FinishWordSession(fixture, first);
        Assert.True(fixture.Engine.Bootstrap().CanReviewToday);
        var states = fixture.Store.GetCardStates(first.Session.DeckId);
        Assert.Equal(30, states.Count);

        var review = fixture.Engine.StartSession(new StartSessionRequest { RepeatDailyTask = true });
        Assert.True(review.Session.IsDailyReview);
        Assert.False(review.IsLocked);
        Assert.Equal(original, FinishWordSession(fixture, review));
        foreach (var state in fixture.Store.GetCardStates(first.Session.DeckId))
        {
            Assert.Equal(states[state.Key].DueUtc, state.Value.DueUtc);
            Assert.Equal(1, state.Value.Repetitions);
        }
        Assert.True(fixture.Engine.Bootstrap().TodayCompleted);

        // 跨日的复习会让出会话，次日自动任务按当地日期纳入到期词。
        fixture.Engine.StartSession(new StartSessionRequest { RepeatDailyTask = true });
        fixture.Options.StartAppOnLock = true;
        fixture.Options.Schedule.Enabled = false;
        var tomorrow = fixture.Clock.UtcNow.ToLocalTime().Date.AddDays(1).AddHours(8);
        var nextMorning = new DateTimeOffset(tomorrow, TimeZoneInfo.Local.GetUtcOffset(tomorrow));
        fixture.Clock.Advance(nextMorning - fixture.Clock.UtcNow);
        fixture.Engine.Tick();
        var second = fixture.Engine.View();
        Assert.False(second.Session.IsDailyReview);
        Assert.True(second.IsLocked);
        Assert.Equal(new DailyWordCountsDto(30, 30), second.Session.WordCounts);
        Assert.Equal(60, second.Test.Total);
        var secondWords = FinishWordSession(fixture, second);
        Assert.Equal(60, secondWords.Length);
        Assert.All(original, word => Assert.Contains(word, secondWords));
        Assert.Equal(0, fixture.Engine.Stats().Violations);
    }

    internal static string[] FinishWordSession(GuardEngineFixture fixture, SessionViewDto view)
    {
        var id = view.Session.Id;
        for (var i = 0; i < view.Test.Total * 3 && !view.Test.Available; i++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(fixture.Engine.Answer(Answer(view)).Accepted);
            view = fixture.Engine.View();
            Assert.NotNull(view.Card);
        }

        fixture.Engine.StartTest(new TestStartRequest { SessionId = id });
        var plan = JsonDefaults.Deserialize<TestPlan>(fixture.Store.GetSession(id)!.TestQuestionsJson!)!;
        foreach (var question in plan.Questions)
        {
            Assert.True(fixture.Engine.AnswerTest(new TestAnswerRequest
            {
                SessionId = id,
                QuestionId = question.Id,
                OptionIndex = question.CorrectIndex,
                Spelling = question.Kind == TestQuestionKind.Spelling ? question.Answer : null,
            }).Correct);
        }

        Assert.Equal(SessionStatus.Completed, fixture.Store.GetSession(id)!.Status);
        return plan.Questions.Select(question => question.CardId).OrderBy(cardId => cardId, StringComparer.Ordinal).ToArray();
    }

    [Theory]
    [InlineData(TestQuestionKind.Meaning, 1)]
    [InlineData(TestQuestionKind.Spelling, 2)]
    public void ExtraStudyLocksUntilTestPassesAndKeepsTheDailyTask(TestQuestionKind testMode, int count)
    {
        using var fixture = new GuardEngineFixture();
        fixture.Options.TestMode = testMode;
        fixture.Arm();
        var request = new StartSessionRequest { ExtraNewWords = count };
        Assert.Equal("extra_unavailable", Assert.Throws<GuardException>(() => fixture.Engine.StartSession(request)).Code);

        var first = fixture.Engine.StartSession(Request(words: 3));
        Assert.Equal("session_in_progress", Assert.Throws<GuardException>(() => fixture.Engine.StartSession(request)).Code);
        var originals = FinishWordSession(fixture, first);
        var day = fixture.Engine.Bootstrap();
        Assert.True(day.TodayCompleted);
        Assert.False(day.Locked);
        Assert.True(day.ExtraWordLimit >= count);
        Assert.Equal(first.Session.DeckName, day.ExtraDeckName);
        Assert.Equal("extra_invalid_count", Assert.Throws<GuardException>(() =>
            fixture.Engine.StartSession(new StartSessionRequest { ExtraNewWords = 0 })).Code);

        var extra = fixture.Engine.StartSession(request);
        Assert.True(extra.Session.IsExtraStudy);
        Assert.False(extra.Session.TrainingMode);
        Assert.True(extra.IsLocked);
        Assert.Equal(new DailyWordCountsDto(count, 0), extra.Session.WordCounts);
        Assert.Equal(count, extra.Test.Total);
        Assert.False(extra.Test.Available);
        Assert.Throws<GuardException>(() => fixture.Engine.StartTest(new TestStartRequest { SessionId = extra.Session.Id }));
        Assert.DoesNotContain(extra.Card!.Id, originals);
        var extraIds = FinishWordSession(fixture, extra);
        Assert.Equal(count, extraIds.Length);
        Assert.Empty(extraIds.Intersect(originals));

        day = fixture.Engine.Bootstrap();
        Assert.True(day.TodayCompleted);
        Assert.False(day.Locked);
        Assert.True(day.CanReviewToday);
        var repeat = fixture.Engine.StartSession(new StartSessionRequest { RepeatDailyTask = true });
        Assert.False(repeat.IsLocked);
        Assert.Equal(originals, FinishWordSession(fixture, repeat));
        Assert.Equal(3 + count, fixture.Engine.Stats().Last7Days[^1].StudiedWords);

        var tomorrow = fixture.Clock.UtcNow.ToLocalTime().Date.AddDays(1).AddHours(8);
        fixture.Clock.Advance(new DateTimeOffset(tomorrow) - fixture.Clock.UtcNow);
        fixture.Engine.Tick();
        var next = fixture.Engine.StartSession(Request(words: 3));
        Assert.Equal(new DailyWordCountsDto(3, 3 + count), next.Session.WordCounts);
        Assert.Empty(fixture.Session().WordPlan!.NewCardIds.Intersect(extraIds));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void ExtraStudyStaysUnlockedWhenTheDailyContractIsOff(int scheduledEndOffset)
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();
        var first = fixture.Engine.StartSession(Request(words: 3));
        FinishWordSession(fixture, first);
        var scheduledEnd = scheduledEndOffset == 0 ? (DateTimeOffset?)null : fixture.Clock.UtcNow.AddDays(scheduledEndOffset);
        fixture.Store.SetMeta("lock.auto_arm", "0");
        fixture.Store.SetMetaTime("lock.hard_end", scheduledEnd);

        var completed = fixture.Engine.Bootstrap();
        Assert.True(completed.TodayCompleted);
        Assert.True(completed.ExtraWordLimit > 0);
        Assert.Null(completed.ExtraStudyUnavailableReason);

        var extra = fixture.Engine.StartSession(new StartSessionRequest { ExtraNewWords = 1 });
        Assert.False(extra.IsLocked);
        Assert.Null(extra.Session.HardLockEndUtc);
        var during = fixture.Engine.Bootstrap();
        Assert.False(during.Locked);
        Assert.False(during.Armed);
        Assert.Equal(0, during.ArmRemainingMs);
        fixture.Engine.Tick();
        Assert.False(fixture.Engine.View().IsLocked);

        FinishWordSession(fixture, extra);
        var after = fixture.Engine.Bootstrap();
        Assert.False(after.Locked);
        Assert.True(after.TodayCompleted);
        Assert.True(after.CanReviewToday);
        Assert.Equal("0", fixture.Store.GetMeta("lock.auto_arm"));
        Assert.Equal(scheduledEnd, fixture.Engine.HardLockEndLocked());
    }

    [Fact]
    public void CompletedDayReportsWhyExtraStudyCannotStartWhenTheDeckHasNoNewWords()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = BuiltInDeck.Id });
        fixture.Arm();
        var first = fixture.Engine.StartSession(Request(words: 3));
        FinishWordSession(fixture, first);

        var deck = fixture.Store.GetDeck(BuiltInDeck.Id)!;
        foreach (var card in deck.Cards)
        {
            fixture.Store.SaveCardState(deck.Id, SrsState.New(card.Id), fixture.Clock.UtcNow);
        }

        var completed = fixture.Engine.Bootstrap();
        Assert.True(completed.TodayCompleted);
        Assert.Equal(0, completed.ExtraWordLimit);
        Assert.Equal(deck.Name, completed.ExtraDeckName);
        Assert.Contains(deck.Name, completed.ExtraStudyUnavailableReason);
    }

    [Fact]
    public void DeckProgressTracksEffectiveTimeByDayAndVerifiesLongTermMastery()
    {
        using var fixture = new GuardEngineFixture();
        var selected = fixture.Engine.Decks().Single(deck => deck.Id == BuiltInDeck.Id);
        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = selected.Id });
        var deck = fixture.Store.GetDeck(selected.Id)!;
        var other = fixture.Engine.Decks().First(info => info.Id != selected.Id);
        var card = SrsState.New(deck.Cards[0].Id);
        var started = fixture.Clock.UtcNow.AddDays(-100);
        card = EbbinghausScheduler.Review(card, 5, started);
        for (var i = 0; i < 5; i++)
        {
            card = EbbinghausScheduler.Review(card, 5, card.DueUtc!.Value);
        }

        fixture.Store.SaveCardState(deck.Id, card, started);
        Assert.Equal(0, fixture.Engine.Stats().MasteredWords);
        card = EbbinghausScheduler.Review(card, 5, card.DueUtc!.Value);
        fixture.Store.SaveCardState(deck.Id, card, started);
        fixture.Store.SaveCardState(deck.Id, new SrsState { CardId = deck.Cards[1].Id, Repetitions = 7 }, started);

        var yesterday = fixture.Clock.UtcNow.ToLocalTime().Date;
        var justBeforeMidnight = new DateTimeOffset(yesterday.AddDays(1).AddSeconds(-2));
        fixture.Clock.Advance(justBeforeMidnight - fixture.Clock.UtcNow);
        fixture.Arm();
        var view = fixture.Engine.StartSession(Request(words: 3));
        fixture.Engine.Tick();
        fixture.Engine.Heartbeat(new HeartbeatRequest { SessionId = view.Session.Id, IdleSeconds = 0 });
        fixture.Clock.Advance(TimeSpan.FromSeconds(4));
        fixture.Engine.Tick();
        fixture.Engine.Heartbeat(new HeartbeatRequest { SessionId = view.Session.Id, IdleSeconds = 999 });
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        fixture.Engine.Tick();
        Assert.True(fixture.Engine.Answer(Answer(view)).Accepted);

        var stats = fixture.Engine.Stats();
        Assert.Equal(deck.Name, stats.DeckName);
        Assert.Equal(deck.Cards.Count, stats.TotalWords);
        Assert.Equal(1, stats.MasteredWords);
        Assert.Equal(2, stats.Last7Days[^2].StudiedSeconds);
        Assert.Equal(2, stats.Last7Days[^1].StudiedSeconds);
        Assert.Equal(1, stats.Last7Days[^1].StudiedWords);
        Assert.Equal(2, stats.CurrentStreakDays);

        // 旧版会话仍有总时长可用，即使没有逐日计时数据。
        fixture.Store.SaveSession(new StudySession
        {
            DeckId = deck.Id,
            StartedUtc = justBeforeMidnight.AddDays(-1),
            EndedUtc = justBeforeMidnight,
            StudiedSeconds = 13,
            Status = SessionStatus.Completed,
        });
        Assert.Equal(15, fixture.Engine.Stats().Last7Days[^2].StudiedSeconds);

        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = other.Id });
        Assert.Equal(deck.Name, fixture.Engine.Stats().DeckName);
        fixture.Engine.SetLockArmed(new LockAdminRequest { Armed = false });
        stats = fixture.Engine.Stats();
        Assert.Equal(other.Name, stats.DeckName);
        Assert.Equal(other.CardCount, stats.TotalWords);
        Assert.Equal(0, stats.MasteredWords);
        Assert.All(stats.Last7Days, day =>
        {
            Assert.Equal(0, day.StudiedWords);
            Assert.Equal(0, day.StudiedSeconds);
        });
    }

    [Fact]
    public void FinishingTodayDisarmsAndTodayShowsCompleted()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();
        Assert.True(fixture.Engine.ForcedStatus().Armed);
        Assert.False(fixture.Engine.Bootstrap().TodayCompleted);

        var view = fixture.Engine.StartSession(Request(words: 4));
        var sessionId = view.Session.Id;

        for (var i = 0; i < 12 && !fixture.Engine.View().Test.Available; i++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(4));
            var result = fixture.Engine.Answer(Answer(view));
            Assert.True(result.Accepted, result.RejectedReason);
            view = fixture.Engine.View();
        }

        var started = fixture.Engine.StartTest(new TestStartRequest { SessionId = sessionId });
        Assert.NotNull(started.Current);

        var plan = JsonDefaults.Deserialize<TestPlan>(
            fixture.Store.GetSession(sessionId)!.TestQuestionsJson!)!;
        foreach (var question in plan.Questions)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(3));
            fixture.Engine.AnswerTest(new TestAnswerRequest
            {
                SessionId = sessionId,
                QuestionId = question.Id,
                OptionIndex = question.Kind == TestQuestionKind.Spelling ? -1 : question.CorrectIndex,
                Spelling = question.Kind == TestQuestionKind.Spelling ? question.Answer : null,
                ElapsedMs = 1200,
            });
        }

        Assert.Equal(SessionStatus.Completed, fixture.Store.GetSession(sessionId)!.Status);

        // 任务完成 = 今天的武装结束；首页据此显示"今日已完成"，不再显示"已武装"。
        Assert.False(fixture.Engine.ForcedStatus().Armed);
        Assert.True(fixture.Engine.Bootstrap().TodayCompleted);

        // 而且不能靠"再开一个会话"继续练：没武装时 StartSession 会被拒绝。
        var ex = Assert.Throws<GuardException>(() => fixture.Engine.StartSession(Request(words: 4)));
        Assert.Equal("not_armed", ex.Code);
    }

    [Fact]
    public void ArmLimitDisarmsAndEndsTheSession()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Options.ArmLimitMinutes = 1;
        fixture.Arm();

        var view = fixture.Engine.StartSession(Request(words: 4));
        var sessionId = view.Session.Id;
        Assert.True(fixture.Engine.ForcedStatus().Armed);

        fixture.Clock.Advance(TimeSpan.FromSeconds(61));
        fixture.Engine.Tick();

        Assert.False(fixture.Engine.ForcedStatus().Armed);
        var stored = fixture.Store.GetSession(sessionId)!;
        Assert.Equal(SessionStatus.AutoReleased, stored.Status);
        Assert.Contains("时间上限", stored.LastAbandonReason ?? string.Empty);

        // 到点解除不算违约（这是安全阀，不是放弃）。
        Assert.Equal(0, fixture.Engine.Stats().Violations);
    }

    [Fact]
    public void CompletedDayRearmsOnTheNextDay()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Options.Schedule.Enabled = false; // 全天锁，任何时刻都在窗口内
        fixture.Options.AutoRearmDaily = true;
        fixture.Arm(2);

        var view = fixture.Engine.StartSession(Request(words: 4));
        var sessionId = view.Session.Id;
        for (var i = 0; i < 12 && !fixture.Engine.View().Test.Available; i++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(4));
            var result = fixture.Engine.Answer(Answer(view));
            Assert.True(result.Accepted, result.RejectedReason);
            view = fixture.Engine.View();
        }

        fixture.Engine.StartTest(new TestStartRequest { SessionId = sessionId });
        var plan = JsonDefaults.Deserialize<TestPlan>(
            fixture.Store.GetSession(sessionId)!.TestQuestionsJson!)!;
        foreach (var question in plan.Questions)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(3));
            fixture.Engine.AnswerTest(new TestAnswerRequest
            {
                SessionId = sessionId,
                QuestionId = question.Id,
                OptionIndex = question.Kind == TestQuestionKind.Spelling ? -1 : question.CorrectIndex,
                Spelling = question.Kind == TestQuestionKind.Spelling ? question.Answer : null,
                ElapsedMs = 1200,
            });
        }

        Assert.False(fixture.Engine.ForcedStatus().Armed);

        // 第二天进入时间窗：自动重新武装（否则"每天锁定"只生效一天）。
        fixture.Clock.Advance(TimeSpan.FromHours(24));
        fixture.Engine.Tick();
        Assert.True(fixture.Engine.ForcedStatus().Armed);
        Assert.False(fixture.Engine.Bootstrap().TodayCompleted);
    }

    [Fact]
    public void LearningSettingsCannotLowerDailyWordsWhileArmed()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        var saved = fixture.Engine.SetLearningSettings(new LearningSettingsDto
        {
            DailyWords = 50,
            ArmLimitMinutes = 120,
            AutoRearmDaily = true,
        });
        Assert.Equal(50, saved.DailyWords);
        Assert.Equal(120, saved.ArmLimitMinutes);

        var clamped = fixture.Engine.SetLearningSettings(new LearningSettingsDto
        {
            DailyWords = 10,
            ArmLimitMinutes = 120,
            AutoRearmDaily = true,
        });

        Assert.Equal(50, clamped.DailyWords);
        Assert.Contains("只能往上调", clamped.Message ?? string.Empty);
        Assert.Equal(50, fixture.Engine.Bootstrap().DailyWords);
    }

    [Fact]
    public void ArmedModeStillAllowsChangingLearningSettingsButNotDisablingAutoRearm()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        // 时间窗在武装后只读，但每日词量与武装上限不是"锁定时段"，应该还能改。
        var schedule = fixture.Engine.Schedule();
        Assert.True(schedule.Armed);
        Assert.False(schedule.Editable);

        var raised = fixture.Engine.SetLearningSettings(new LearningSettingsDto
        {
            DailyWords = 60,
            ArmLimitMinutes = 90,
            AutoRearmDaily = true,
        });
        Assert.Equal(60, raised.DailyWords);
        Assert.Equal(90, raised.ArmLimitMinutes);
        Assert.Equal(60, fixture.Engine.Bootstrap().DailyWords);

        // 但"每天自动重新武装"不能在武装中关掉，否则等于给自己留明天的后门。
        var ex = Assert.Throws<GuardException>(() => fixture.Engine.SetLearningSettings(new LearningSettingsDto
        {
            DailyWords = 60,
            ArmLimitMinutes = 90,
            AutoRearmDaily = false,
        }));
        Assert.Equal("auto_rearm_locked", ex.Code);
        Assert.True(fixture.Engine.Bootstrap().AutoRearmDaily);
    }

    [Fact]
    public void ReenteringTheTestPageRestartsTheQuestionTimer()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        var view = fixture.Engine.StartSession(Request(words: 4));
        var sessionId = view.Session.Id;

        for (var i = 0; i < 12 && !fixture.Engine.View().Test.Available; i++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(4));
            var result = fixture.Engine.Answer(Answer(view));
            Assert.True(result.Accepted, result.RejectedReason);
            view = fixture.Engine.View();
        }

        var started = fixture.Engine.StartTest(new TestStartRequest { SessionId = sessionId });
        Assert.NotNull(started.Current);

        // 离开测试页 30 秒再回来：这一题要重新计时，不能沿用旧的时间戳。
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        var resumed = fixture.Engine.StartTest(new TestStartRequest { SessionId = sessionId });
        Assert.NotNull(resumed.Current);
        Assert.True(resumed.Current!.SecondsLeft > 15, $"重新进入后的剩余秒数 = {resumed.Current.SecondsLeft}");

        var plan = JsonDefaults.Deserialize<TestPlan>(
            fixture.Store.GetSession(sessionId)!.TestQuestionsJson!)!;
        var question = plan.Questions[0];
        var answer = fixture.Engine.AnswerTest(new TestAnswerRequest
        {
            SessionId = sessionId,
            QuestionId = question.Id,
            OptionIndex = question.Kind == TestQuestionKind.Spelling ? -1 : question.CorrectIndex,
            Spelling = question.Kind == TestQuestionKind.Spelling ? question.Answer : null,
            ElapsedMs = 800,
        });

        Assert.True(answer.Accepted, answer.RejectedReason);
        Assert.True(answer.Correct, "重新进入测试页后，点了正确答案不应该再被判成超时。");
        Assert.False(answer.TimedOut);
    }

    [Fact]
    public void FailedTestKeepsTheLockAndRequiresReviewingWrongWords()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        var view = fixture.Engine.StartSession(Request(words: 4));
        var sessionId = view.Session.Id;

        for (var i = 0; i < 12 && !fixture.Engine.View().Test.Available; i++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(4));
            fixture.Engine.Answer(Answer(view));
            view = fixture.Engine.View();
        }

        Assert.True(fixture.Engine.View().Test.Available);
        fixture.Engine.StartTest(new TestStartRequest { SessionId = sessionId });

        var plan = JsonDefaults.Deserialize<TestPlan>(
            fixture.Store.GetSession(sessionId)!.TestQuestionsJson!)!;

        // 第一题故意答错（选项里挑一个不是正确答案的下标）。
        var first = plan.Questions[0];
        var wrongIndex = first.CorrectIndex == 0 ? 1 : 0;
        var wrong = fixture.Engine.AnswerTest(new TestAnswerRequest
        {
            SessionId = sessionId,
            QuestionId = first.Id,
            OptionIndex = wrongIndex,
            ElapsedMs = 1500,
        });
        Assert.True(wrong.Accepted);
        Assert.False(wrong.Correct);
        Assert.False(wrong.SessionCompleted);

        // 继续提交，直到错题超过允许值。短测也使用同一通过线。
        for (var i = 1; i < plan.Questions.Count && !wrong.Finished; i++)
        {
            var q = plan.Questions[i];
            fixture.Clock.Advance(TimeSpan.FromSeconds(3));
            wrong = fixture.Engine.AnswerTest(new TestAnswerRequest
            {
                SessionId = sessionId,
                QuestionId = q.Id,
                OptionIndex = q.CorrectIndex == 0 ? 1 : 0,
                ElapsedMs = 1500,
            });
        }

        Assert.True(wrong.Finished);
        Assert.True(wrong.Failed);
        Assert.Equal(SessionStatus.Active, fixture.Store.GetSession(sessionId)!.Status);
        Assert.True(fixture.Engine.View().Test.WrongToReview >= 1);

        // 结果页要显示"答对 X / 30"：测试结束后计数不能丢。
        var finished = fixture.Engine.View().Test;
        Assert.Equal(0, finished.Correct);
        Assert.True(finished.Wrong >= 1);
        Assert.Equal(finished.Correct + finished.Wrong, finished.Answered);

        var blocked = Assert.Throws<GuardException>(() =>
            fixture.Engine.StartTest(new TestStartRequest { SessionId = sessionId }));
        Assert.Equal("review_required", blocked.Code);
    }

    [Fact]
    public void AnswersFasterThanTheFloorAreAcceptedButNotCounted()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();
        var view = fixture.Engine.StartSession(Request());
        var cardId = view.Card!.Id;

        var result = fixture.Engine.Answer(Answer(view, reactionMs: 10));

        Assert.True(result.Accepted);
        Assert.Equal(0, result.Progress.Answered);
        Assert.Contains("太快", result.Feedback);
        Assert.Equal(0, fixture.Session().Answered);

        // 不计入统计的那一次不能把卡片换掉，否则用户会觉得"点了没反应、进度也不动"。
        Assert.Equal(cardId, result.NextCard!.Id);
        Assert.Equal(cardId, fixture.Engine.View().Card!.Id);
        Assert.Equal(1, fixture.Engine.View().Test.Introduced);
    }

    [Fact]
    public void SameCardCanBeAnsweredAgainRightAway()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();
        var view = fixture.Engine.StartSession(Request());
        var request = Answer(view);

        Assert.True(fixture.Engine.Answer(request).Accepted);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = fixture.Engine.Answer(request);

        // 之前"同一张卡 3 秒内重复提交直接拒收"已经取消：
        // 现在重复提交会被正常受理，只是间隔不足 250 ms 的那次不计入统计。
        Assert.True(second.Accepted);
        Assert.Equal(2, fixture.Session().Answered);
    }

    [Fact]
    public void AbandonNeedsCooldownAndAHandwrittenReason()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();
        fixture.Engine.StartSession(Request());

        var state = fixture.Engine.StartAbandon();
        Assert.True(state.Pending);
        Assert.False(state.CanConfirm);

        var tooEarly = Assert.Throws<GuardException>(() => fixture.Engine.ConfirmAbandon(new AbandonRequest
        {
            SessionId = fixture.Session().Id.ToString("N"),
            Reason = "我今天真的很不想学英语，求放过",
        }));
        Assert.Equal("cooldown_active", tooEarly.Code);

        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        fixture.Engine.Tick();
        Assert.True(fixture.Engine.AbandonState().CanConfirm);

        var tooShort = Assert.Throws<GuardException>(() => fixture.Engine.ConfirmAbandon(new AbandonRequest
        {
            SessionId = fixture.Session().Id.ToString("N"),
            Reason = "不想学",
        }));
        Assert.Equal("reason_too_short", tooShort.Code);

        var done = fixture.Engine.ConfirmAbandon(new AbandonRequest
        {
            SessionId = fixture.Session().Id.ToString("N"),
            Reason = "今天发烧到 39 度，实在撑不住，先记一次违约。",
        });

        Assert.True(done.Ok);
        Assert.Equal(SessionStatus.Abandoned, fixture.Store.ListSessions(1)[0].Status);
        Assert.Contains(fixture.Store.ListViolations(50), v => v.Kind == ViolationKind.SessionAbandoned);
    }

    [Fact]
    public void RestartDuringSessionRecordsViolationAndKeepsLock()
    {
        var root = Path.Combine(Path.GetTempPath(), "studylock-tests", Guid.NewGuid().ToString("N"));
        var paths = AppPaths.Resolve(root);
        paths.EnsureCreated();
        var clock = new ManualClock(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
        var options = new GuardOptions { StartAppOnLock = false, AllowTrainingMode = true };

        try
        {
            var storeA = new SqliteStore(paths);
            var engineA = new GuardEngine(paths, options, storeA, new PlainFileSecretStore(paths.HmacKeyFile), clock, null, new NullAppLauncher());
            engineA.Start();
            engineA.SetLockArmed(new LockAdminRequest { Armed = true, Days = 5 });
            var view = engineA.StartSession(Request());
            var sessionId = view.Session.Id;
            engineA.Dispose();

            var storeB = new SqliteStore(paths);
            var engineB = new GuardEngine(paths, options, storeB, new PlainFileSecretStore(paths.HmacKeyFile), clock, null, new NullAppLauncher());
            engineB.Start();

            Assert.True(engineB.HasActiveSession);
            Assert.Equal(sessionId, engineB.View().Session.Id);
            Assert.Contains(storeB.ListViolations(50), v => v.Kind == ViolationKind.RestartDuringSession);

            engineB.Dispose();
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void ClockRollbackIsRecordedAsViolation()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();
        fixture.Engine.StartSession(Request());
        fixture.Engine.Tick();

        fixture.Clock.SetWallClock(fixture.Clock.UtcNow.AddMinutes(-30));
        fixture.Engine.Tick();

        Assert.Contains(fixture.Store.ListViolations(50), v => v.Kind == ViolationKind.ClockTampered);
    }

    [Fact]
    public void SessionTimesOutAtMaxDuration()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();
        var view = fixture.Engine.StartSession(Request(maxDuration: 10));

        fixture.Clock.Advance(TimeSpan.FromMinutes(11));
        fixture.Engine.Tick();

        // 超时后会话已经结束，GetOpenSession 会返回 null，所以先记下 id 再回查。
        var session = fixture.Store.GetSession(view.Session.Id);
        Assert.NotNull(session);
        Assert.Equal(SessionStatus.TimedOut, session!.Status);
        Assert.Contains(fixture.Store.ListViolations(50), v => v.Kind == ViolationKind.SessionTimeout);
    }

    [Fact]
    public void SupervisorSignatureEndsSessionOnlyWithTheMatchingKey()
    {
        using var fixture = new GuardEngineFixture();
        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
        File.WriteAllText(fixture.Paths.BuddyPublicKeyFile, publicPem);

        fixture.Arm();
        fixture.Engine.StartSession(Request());
        var challenge = fixture.Engine.CreateCloseChallenge();

        var (otherPrivate, _) = EcdsaKeys.GenerateP256();
        var bad = Assert.Throws<GuardException>(() => fixture.Engine.SubmitCloseResponse(new CloseSubmitRequest
        {
            SessionId = fixture.Session().Id.ToString("N"),
            ResponseCode = UnlockResponseCodec.Create(challenge.ChallengeCode, otherPrivate),
            Reason = "试一试",
        }));
        Assert.Equal("signature_invalid", bad.Code);

        var result = fixture.Engine.SubmitCloseResponse(new CloseSubmitRequest
        {
            SessionId = fixture.Session().Id.ToString("N"),
            ResponseCode = UnlockResponseCodec.Create(challenge.ChallengeCode, privatePem),
            Reason = "考试当天急性肠胃炎，去医院了。",
        });

        Assert.True(result.Released);
        Assert.Equal(SessionStatus.EmergencyReleased, fixture.Store.ListSessions(1)[0].Status);
        Assert.False(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
        Assert.Contains(fixture.Store.ListViolations(50), v => v.Kind == ViolationKind.EmergencyExitUsed);
    }

    [Fact]
    public void CloseChallengeCannotBeIssuedWithoutAnActiveSession()
    {
        using var fixture = new GuardEngineFixture();
        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
        File.WriteAllText(fixture.Paths.BuddyPublicKeyFile, publicPem);
        fixture.Arm();
        fixture.Engine.StartSession(Request());

        var challenge = fixture.Engine.CreateCloseChallenge();
        fixture.Engine.SubmitCloseResponse(new CloseSubmitRequest
        {
            SessionId = fixture.Session().Id.ToString("N"),
            ResponseCode = UnlockResponseCodec.Create(challenge.ChallengeCode, privatePem),
        });

        var reused = Assert.Throws<GuardException>(() => fixture.Engine.CreateCloseChallenge());
        Assert.Equal("no_active_session", reused.Code);
    }

    [Fact]
    public void DelayedReleaseWaitsAndThenAutoReleases()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();
        fixture.Engine.StartSession(Request());

        var info = fixture.Engine.RequestRelease(new ReleaseRequestDto
        {
            SessionId = fixture.Session().Id.ToString("N"),
            Reason = "下周有期末考试，需要暂停锁定。",
        });

        Assert.Equal(ReleaseState.Waiting, info.State);
        Assert.True(info.RemainingMs > 0);
        Assert.True(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));

        fixture.Clock.Advance(TimeSpan.FromDays(8));
        fixture.Engine.Tick();

        Assert.Equal(SessionStatus.AutoReleased, fixture.Store.ListSessions(1)[0].Status);
        Assert.False(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
    }

    [Fact]
    public void AdminApprovalReleasesImmediately()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();
        fixture.Engine.StartSession(Request());
        fixture.Engine.RequestRelease(new ReleaseRequestDto
        {
            SessionId = fixture.Session().Id.ToString("N"),
            Reason = "医生建议休息一周。",
        });

        var result = fixture.Engine.ApproveRelease(new ReleaseDecisionRequest { Note = "同意，注意身体。" });

        Assert.True(result.Ok);
        Assert.False(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
        Assert.Equal(SessionStatus.AutoReleased, fixture.Store.ListSessions(1)[0].Status);
    }

    [Fact]
    public void TamperedSessionStateIsDetectedOnStartup()
    {
        var root = Path.Combine(Path.GetTempPath(), "studylock-tests", Guid.NewGuid().ToString("N"));
        var paths = AppPaths.Resolve(root);
        paths.EnsureCreated();
        var clock = new ManualClock(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
        var options = new GuardOptions { StartAppOnLock = false, AllowTrainingMode = true };

        try
        {
            var storeA = new SqliteStore(paths);
            var engineA = new GuardEngine(paths, options, storeA, new PlainFileSecretStore(paths.HmacKeyFile), clock, null, new NullAppLauncher());
            engineA.Start();
            engineA.SetLockArmed(new LockAdminRequest { Armed = true, Days = 5 });
            engineA.StartSession(Request());

            var tampered = storeA.GetOpenSession()!;
            tampered.RemainingMs += 60 * 60 * 1000;
            storeA.SaveSession(tampered);
            engineA.Dispose();

            var storeB = new SqliteStore(paths);
            var engineB = new GuardEngine(paths, options, storeB, new PlainFileSecretStore(paths.HmacKeyFile), clock, null, new NullAppLauncher());
            engineB.Start();

            Assert.Contains(storeB.ListViolations(50), v => v.Kind == ViolationKind.StateTampered);
            engineB.Dispose();
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void BundledDecksAreSelectableAndSwitchingPreservesTheActiveSession()
    {
        using var fixture = new GuardEngineFixture();
        var decks = fixture.Engine.Decks();
        Assert.Collection(decks.Take(3),
            deck => { Assert.Equal("四级词汇", deck.Name); Assert.Equal(4344, deck.CardCount); Assert.True(deck.IsSelected); },
            deck => { Assert.Equal("六级词汇", deck.Name); Assert.Equal(6053, deck.CardCount); },
            deck => { Assert.Equal("托福雅思词汇", deck.Name); Assert.Equal(8653, deck.CardCount); });

        var sixth = decks.Single(deck => deck.Name == "六级词汇");
        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = sixth.Id });
        Assert.Equal("六级词汇", fixture.Engine.Bootstrap().PlannedDeckName);

        fixture.Arm();
        var session = fixture.Engine.StartSession(new StartSessionRequest { UseLearningDefaults = true });
        Assert.Equal(sixth.Id, session.Session.DeckId);
        Assert.Equal("the", session.Card!.Word);
        Assert.Equal("[ðə]", session.Card.Phonetic);
        Assert.StartsWith("art.", session.Card.Meaning);

        var custom = fixture.Engine.ImportDeck(new DeckImportRequest
        {
            DeckName = "My Vocabulary",
            FileName = "my-words.txt",
            CardsJson = "abandon 放弃\nambiguous 模棱两可\nanticipate 预料",
        });
        var changed = fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = custom.Id });
        Assert.Contains("下次会话", changed.Message);
        Assert.Equal(custom.Id, fixture.Engine.Decks().Single(deck => deck.IsSelected).Id);
        Assert.Equal(sixth.Id, fixture.Engine.View().Session.DeckId);
    }

    [Fact]
    public void DeletingSelectedCustomDeckRemovesItsReviewProgressAndSelectsCet4()
    {
        using var fixture = new GuardEngineFixture();
        const string text = "abandon 放弃\nambiguous 模棱两可\nanticipate 预料";
        var deck = fixture.Engine.ImportDeck(new DeckImportRequest { DeckName = "Delete me", FileName = "words.txt", CardsJson = text });
        var keep = fixture.Engine.ImportDeck(new DeckImportRequest { DeckName = "Keep me", FileName = "words.txt", CardsJson = text });
        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = deck.Id });
        var state = SrsState.New("abandon");
        fixture.Store.SaveCardState(deck.Id, state, fixture.Clock.UtcNow);
        fixture.Store.SaveCardState(keep.Id, state, fixture.Clock.UtcNow);

        var request = new DeckDeleteRequest { DeckId = deck.Id };
        var result = fixture.Engine.DeleteDeck(request);

        Assert.True(result.Ok);
        Assert.Contains("四级词汇", result.Message);
        Assert.Null(fixture.Store.GetDeck(deck.Id));
        Assert.Empty(fixture.Store.GetCardStates(deck.Id));
        Assert.Single(fixture.Store.GetCardStates(keep.Id));
        Assert.Equal("四级词汇", fixture.Engine.Decks().Single(d => d.IsSelected).Name);
        Assert.True(fixture.Engine.DeleteDeck(request).Ok);
    }

    [Fact]
    public void DeleteRejectsAllBuiltInsAndTheDeckUsedByAnOpenSession()
    {
        using var fixture = new GuardEngineFixture();
        var builtIns = fixture.Engine.Decks().Where(deck => deck.IsBuiltIn).ToList();
        Assert.Equal(4, builtIns.Count);
        foreach (var builtIn in builtIns)
        {
            var error = Assert.Throws<GuardException>(() => fixture.Engine.DeleteDeck(new DeckDeleteRequest { DeckId = builtIn.Id }));
            Assert.Equal("deck_protected", error.Code);
        }

        var custom = fixture.Engine.ImportDeck(new DeckImportRequest
        {
            DeckName = "Active Words",
            FileName = "words.txt",
            CardsJson = "abandon 放弃\nambiguous 模棱两可\nanticipate 预料",
        });
        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = custom.Id });
        fixture.Arm();
        fixture.Engine.StartSession(new StartSessionRequest { UseLearningDefaults = true });

        var inUse = Assert.Throws<GuardException>(() => fixture.Engine.DeleteDeck(new DeckDeleteRequest { DeckId = custom.Id }));
        Assert.Equal("deck_in_use", inUse.Code);
        Assert.Equal(custom.Id, fixture.Engine.View().Session.DeckId);
    }

    [Fact]
    public void SelectedDeckPersistsAndIsUsedByAutomaticSessions()
    {
        using var fixture = new GuardEngineFixture();
        var expected = fixture.Engine.Decks().Single(deck => deck.Name == "托福雅思词汇");
        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = expected.Id });
        fixture.Arm();
        fixture.Engine.Dispose();

        fixture.Options.StartAppOnLock = true;
        fixture.Options.Schedule.Enabled = false;
        using var store = new SqliteStore(fixture.Paths);
        using var restored = new GuardEngine(fixture.Paths, fixture.Options, store,
            new PlainFileSecretStore(fixture.Paths.HmacKeyFile), fixture.Clock, null, new NullAppLauncher());
        restored.Start();

        Assert.Equal(expected.Id, restored.Decks().Single(deck => deck.IsSelected).Id);
        Assert.Equal(expected.Id, restored.Bootstrap().Session!.DeckId);
    }

    [Fact]
    public void LearnerAndAdminCanImportTxtWithASeparateDeckName()
    {
        using var fixture = new GuardEngineFixture();
        const string text = "abandon 放弃\nambiguous：模棱两可的\nanticipate\t预料";
        var request = new DeckImportRequest
        {
            DeckName = "学习者词表",
            FileName = "words.txt",
            CardsJson = text,
        };

        var imported = fixture.Engine.ImportDeck(JsonDefaults.Deserialize<DeckImportRequest>(JsonDefaults.Serialize(request))!);
        Assert.Equal(3, imported.CardCount);
        Assert.Equal("放弃", fixture.Store.GetDeck(imported.Id)!.Cards[0].Meaning);

        var published = fixture.Engine.Publish(new PublishRequest { DeckName = "管理员词表", FileName = "words.TXT", CardsJson = text });
        Assert.True(published.Ok, published.Message);
        Assert.Equal(3, published.CardCount);

        request.CardsJson += "\n\nunfinished";
        var error = Assert.Throws<GuardException>(() => fixture.Engine.ImportDeck(request));
        Assert.Equal("bad_deck", error.Code);
        Assert.Contains("第 5 行", error.Message);
        Assert.Equal(3, fixture.Store.GetDeck(imported.Id)!.Cards.Count);
    }

    [Fact]
    public void PublishRegistersDeckAndEmergencyKey()
    {
        using var fixture = new GuardEngineFixture();
        var (_, publicPem) = EcdsaKeys.GenerateP256();
        const string csv = "word,meaning\nabandon,放弃\nability,能力\nabsorb,吸收\n";

        var result = fixture.Engine.Publish(new PublishRequest
        {
            DeckName = "测试词库",
            CardsJson = csv,
            ReleasePublicKeyPem = publicPem,
        });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(3, result.CardCount);
        Assert.Contains(fixture.Engine.Decks(), d => d.Name == "测试词库");
        Assert.True(fixture.Engine.Status().EmergencyKeyConfigured);
    }

    [Fact]
    public void MaintenanceModeSuspendsLocking()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        var result = fixture.Engine.SetMaintenance(new MaintenanceRequest
        {
            Enabled = true,
            Minutes = 30,
            Reason = "重装显卡驱动",
        });

        Assert.True(result.Enabled);
        Assert.True(fixture.Engine.InMaintenanceNow(fixture.Clock.UtcNow));
    }

    [Fact]
    public void AdminLockOffDisarmsAndClearsDeadline()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();
        fixture.Engine.StartSession(Request());

        var result = fixture.Engine.SetLockArmed(new LockAdminRequest { Armed = false, Reason = "考试结束了" });

        Assert.True(result.Ok);
        Assert.False(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
        Assert.Null(fixture.Engine.HardLockEndLocked());
    }

[Fact]
    public void UserCanSetDailyScheduleBeforeTheContractIsArmed()
    {
        using var fixture = new GuardEngineFixture();

        var before = fixture.Engine.Schedule();
        Assert.True(before.Editable);
        Assert.Null(before.LockedReason);

        var updated = fixture.Engine.SetScheduleByUser(new SetScheduleRequest
        {
            Enabled = true,
            StartTime = "07:30",
            EndTime = "08:15",
            Days = [1, 2, 3, 4, 5],
        });

        Assert.True(updated.Enabled);
        Assert.Equal("07:30", updated.StartTime);
        Assert.Equal("08:15", updated.EndTime);
        Assert.Equal(5, updated.Days.Count);
        Assert.True(updated.Editable);

        // 设置要真的落到 guardsettings.json，服务重启后仍是这份计划。
        var reloaded = GuardOptions.LoadOrDefault(fixture.Paths);
        Assert.True(reloaded.Schedule.Enabled);
        Assert.Equal("07:30", reloaded.Schedule.StartTime);
        Assert.Equal("08:15", reloaded.Schedule.EndTime);
        Assert.Equal(5, reloaded.Schedule.Days.Count);
    }

    [Fact]
    public void ScheduleCannotBeChangedByStudentOnceArmed()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm(3);

        var schedule = fixture.Engine.Schedule();
        Assert.False(schedule.Editable);
        Assert.False(string.IsNullOrWhiteSpace(schedule.LockedReason));

        var ex = Assert.Throws<GuardException>(() => fixture.Engine.SetScheduleByUser(new SetScheduleRequest
        {
            Enabled = true,
            StartTime = "20:00",
            EndTime = "22:00",
            Days = [1, 2, 3, 4, 5, 6, 7],
        }));

        Assert.Equal("schedule_locked", ex.Code);
    }

    [Fact]
    public void ScheduleRejectsIdenticalStartAndEnd()
    {
        using var fixture = new GuardEngineFixture();

        var ex = Assert.Throws<GuardException>(() => fixture.Engine.SetScheduleByUser(new SetScheduleRequest
        {
            Enabled = true,
            StartTime = "21:00",
            EndTime = "21:00",
            Days = [1, 2, 3],
        }));

        Assert.Equal("bad_schedule", ex.Code);
    }

    [Fact]
    public void TrainingSessionDoesNotFreezeTheDailySchedule()
    {
        using var fixture = new GuardEngineFixture();

        fixture.Engine.StartSession(new StartSessionRequest { TrainingMode = true });
        var session = fixture.Session();
        Assert.True(session.TrainingMode);

        // 训练会话没有契约效力，不该把「设置」页整体锁成只读。
        var schedule = fixture.Engine.Schedule();
        Assert.True(schedule.Editable);
        Assert.Null(schedule.LockedReason);

        var updated = fixture.Engine.SetScheduleByUser(new SetScheduleRequest
        {
            Enabled = false,
            StartTime = "20:00",
            EndTime = "22:00",
            Days = [1, 2, 3, 4, 5],
        });

        Assert.False(updated.Enabled);
    }

    [Fact]
    public void StaleTrainingSessionIsClosedOnRestartWithoutViolation()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Engine.StartSession(new StartSessionRequest { TrainingMode = true });
        var sessionId = fixture.Session().Id;

        // 训练会话挂了 13 小时没动：重启时应悄悄结束（不记违约），
        // 否则「今日」页会一直显示昨天的进度。
        fixture.Clock.Advance(TimeSpan.FromHours(13));

        using var store2 = new SqliteStore(fixture.Paths);
        using var engine2 = new GuardEngine(
            fixture.Paths,
            fixture.Options,
            store2,
            new PlainFileSecretStore(fixture.Paths.HmacKeyFile),
            fixture.Clock,
            logger: null,
            launcher: new NullAppLauncher());
        engine2.Start();

        Assert.Null(fixture.Store.GetOpenSession());
        var closed = fixture.Store.GetSession(sessionId.ToString("N"));
        Assert.NotNull(closed);
        Assert.Equal(SessionStatus.Abandoned, closed!.Status);
        Assert.Equal(0, fixture.Store.CountViolations());
    }

    [Fact]
    public void StaleTrainingSessionEndsOnAnswerAndAllowsStartingAgain()
    {
        using var fixture = new GuardEngineFixture();
        var view = fixture.Engine.StartSession(new StartSessionRequest { TrainingMode = true, TargetWords = 4, DeckId = null });
        var sessionId = view.Session.Id;
        var cardId = view.Card!.Id;

        // 昨天开的训练会话一直挂着：12 小时后不能再往里记答题，
        // 但也不能让"开始训练"一直返回这个旧会话。
        fixture.Clock.Advance(TimeSpan.FromHours(13));

        var result = fixture.Engine.Answer(new AnswerRequest
        {
            SessionId = sessionId,
            CardId = cardId,
            Quality = 3,
            ReactionMs = 900,
        });

        Assert.False(result.Accepted);
        Assert.Contains("12 小时", result.RejectedReason);
        Assert.Null(fixture.Store.GetOpenSession());
        Assert.Equal(SessionStatus.Abandoned, fixture.Store.GetSession(sessionId)!.Status);
        Assert.Equal(0, fixture.Store.CountViolations());

        var restarted = fixture.Engine.StartSession(new StartSessionRequest { TrainingMode = true, TargetWords = 4 });
        Assert.NotEqual(sessionId, restarted.Session.Id);
        Assert.NotNull(restarted.Card);
    }

#if DEBUG
    [Fact]
    public void DevArmEnablesAllDayLockAndAutoDisarms()
    {
        using var fixture = new GuardEngineFixture();

        var message = fixture.Engine.DevArm(1);
        Assert.Contains("1 分钟", message);
        Assert.True(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
        Assert.NotNull(fixture.Engine.DevArmUntil);

        var schedule = fixture.Engine.Schedule();
        Assert.True(schedule.Enabled);
        Assert.Equal("00:00", schedule.StartTime);
        Assert.Equal("23:59", schedule.EndTime);
        Assert.Equal(7, schedule.Days.Count);

        var view = fixture.Engine.StartSession(Request(training: true));
        var sessionId = view.Session.Id;

        fixture.Clock.Advance(TimeSpan.FromSeconds(61));
        fixture.Engine.Tick();

        Assert.False(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
        Assert.Null(fixture.Engine.DevArmUntil);
        Assert.Equal(SessionStatus.MaintenanceCleared, fixture.Store.GetSession(sessionId)!.Status);
    }

    [Fact]
    public void DevArmMarkerIsClearedWhenServiceStartsAgain()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Engine.DevArm(5);
        var view = fixture.Engine.StartSession(Request(training: true));
        var sessionId = view.Session.Id;

        // 模拟服务被强杀：不调用 Dispose，直接用同一份数据再起一个引擎。
        var second = new GuardEngine(
            fixture.Paths,
            fixture.Options,
            fixture.Store,
            new PlainFileSecretStore(fixture.Paths.HmacKeyFile),
            fixture.Clock,
            logger: null,
            launcher: new NullAppLauncher());
        second.Start();

        try
        {
            Assert.False(second.IsArmedNow(fixture.Clock.UtcNow));
            Assert.Null(second.DevArmUntil);
            Assert.Equal(SessionStatus.MaintenanceCleared, fixture.Store.GetSession(sessionId)!.Status);
        }
        finally
        {
            second.Dispose();
        }
    }
#endif

    /// <summary>看门狗拉起失败且错误里带"哈希"时，要额外记一次 AppBinaryMismatch。</summary>
    [Fact]
    public void WatchdogRecordsBinaryMismatchWhenHashCheckFails()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        var launcher = new FailingLauncher("学习界面二进制哈希与清单不一致，拒绝拉起（StudyLock.App.dll）。");
        fixture.Options.StartAppOnLock = true;

        using var engine = new GuardEngine(
            fixture.Paths,
            fixture.Options,
            fixture.Store,
            new PlainFileSecretStore(fixture.Paths.HmacKeyFile),
            fixture.Clock,
            logger: null,
            launcher: launcher);
        engine.Start();

        var view = engine.StartSession(new StartSessionRequest { TargetWords = 3 });
        var sessionId = view.Session.Id;

        // 第一拍记下"从这一刻开始丢失"，第二拍超过 3 秒才动作。
        engine.Tick();
        fixture.Clock.Advance(TimeSpan.FromSeconds(4));
        engine.Tick();

        var violations = fixture.Store.ListViolations(20).Select(v => v.Kind).ToList();
        Assert.Contains(ViolationKind.AppBinaryMismatch, violations);

        // 界面从来没成功启动过，所以不算"被强杀"——只记二进制不一致。
        Assert.DoesNotContain(ViolationKind.AppKilled, violations);
        Assert.Equal(2, launcher.Attempts);
        Assert.Equal(sessionId, fixture.Store.GetOpenSession()!.Id.ToString("N"));
    }

    /// <summary>
    /// 回归：武装后的第一次会话，界面还没来得及启动时，看门狗不能记 AppKilled。
    /// （真机 VM 验收时踩到过：16:57:41 记违约，16:57:45 才拉起界面。）
    /// </summary>
    [Fact]
    public void WatchdogDoesNotRecordKillWhenAppNeverStarted()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        var launcher = new ScriptedLauncher { Running = false, LaunchSucceeds = false };
        fixture.Options.StartAppOnLock = true;

        using var engine = new GuardEngine(
            fixture.Paths,
            fixture.Options,
            fixture.Store,
            new PlainFileSecretStore(fixture.Paths.HmacKeyFile),
            fixture.Clock,
            logger: null,
            launcher: launcher);
        engine.Start();

        engine.StartSession(new StartSessionRequest { TargetWords = 3 });

        engine.Tick();
        fixture.Clock.Advance(TimeSpan.FromSeconds(12));
        engine.Tick();

        var violations = fixture.Store.ListViolations(20).Select(v => v.Kind).ToList();
        Assert.DoesNotContain(ViolationKind.AppKilled, violations);
        Assert.True(launcher.Launches >= 2, "首个 tick 与看门狗都应尝试拉起界面");
    }

    /// <summary>先看到界面在跑、然后消失，才记 AppKilled。</summary>
    [Fact]
    public void WatchdogRecordsKillOnlyAfterAppWasSeenRunning()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Arm();

        var launcher = new ScriptedLauncher { Running = true };
        fixture.Options.StartAppOnLock = true;

        using var engine = new GuardEngine(
            fixture.Paths,
            fixture.Options,
            fixture.Store,
            new PlainFileSecretStore(fixture.Paths.HmacKeyFile),
            fixture.Clock,
            logger: null,
            launcher: launcher);
        engine.Start();

        engine.StartSession(new StartSessionRequest { TargetWords = 3 });

        engine.Tick(); // 看到界面在运行
        launcher.Running = false;
        engine.Tick();
        fixture.Clock.Advance(TimeSpan.FromSeconds(12));
        engine.Tick();

        var violations = fixture.Store.ListViolations(20).Select(v => v.Kind).ToList();
        Assert.Contains(ViolationKind.AppKilled, violations);
    }

    private sealed class ScriptedLauncher : IAppLauncher
    {
        public bool Running { get; set; }

        public bool LaunchSucceeds { get; set; } = true;

        public int Launches { get; private set; }

        public bool IsRunning() => Running;

        public bool TryLaunch(out string? launchError)
        {
            Launches++;
            launchError = null;
            if (LaunchSucceeds)
            {
                Running = true;
            }

            return LaunchSucceeds;
        }
    }

    private sealed class FailingLauncher(string error) : IAppLauncher
    {
        public int Attempts { get; private set; }

        public bool IsRunning() => false;

        public bool TryLaunch(out string? launchError)
        {
            Attempts++;
            launchError = error;
            return false;
        }
    }
}