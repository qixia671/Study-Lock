using StudyLock.Core.Config;
using StudyLock.Core.Import;
using StudyLock.Core.Models;
using StudyLock.Core.Security;
using StudyLock.Core.Srs;
using StudyLock.Core.Study;
using StudyLock.Core.Time;

namespace StudyLock.Tests;

public class EbbinghausSchedulerTests
{
    [Fact]
    public void StudyAdvancesOncePerDayAndForgettingReturnsTheWordTomorrow()
    {
        var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var state = EbbinghausScheduler.Review(SrsState.New("apple"), 5, now);
        Assert.Equal(1, state.IntervalDays);
        Assert.Same(state, EbbinghausScheduler.Review(state, 5, now.AddMinutes(10)));

        state = EbbinghausScheduler.Review(state, 5, state.DueUtc!.Value);
        Assert.Equal(2, state.IntervalDays);
        state = EbbinghausScheduler.Review(state, 5, state.DueUtc!.Value);
        Assert.Equal(4, state.IntervalDays);
        state = EbbinghausScheduler.Review(state, 1, state.DueUtc!.Value);
        Assert.Equal(0, state.Repetitions);
        Assert.Equal(1, state.IntervalDays);
    }

    [Fact]
    public void SchedulingTheThirtyDayReviewDoesNotCountAsMasteredUntilItIsPassed()
    {
        var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var state = EbbinghausScheduler.Review(SrsState.New("apple"), 5, now);
        foreach (var nextInterval in new[] { 2, 4, 7, 15, 30 })
        {
            state = EbbinghausScheduler.Review(state, 5, state.DueUtc!.Value);
            Assert.Equal(nextInterval, state.IntervalDays);
            Assert.False(EbbinghausScheduler.IsMastered(state));
        }

        var pending = state.DueUtc!.Value;
        Assert.Same(state, EbbinghausScheduler.Review(state, 5, pending.AddDays(-1)));
        Assert.True(EbbinghausScheduler.IsMastered(EbbinghausScheduler.Review(state, 5, pending)));
        Assert.False(EbbinghausScheduler.IsMastered(EbbinghausScheduler.Review(state, 1, pending)));
        state.ReviewStage = null;
        state.Repetitions = 7;
        Assert.False(EbbinghausScheduler.IsMastered(state));
    }
}

public class Sm2SchedulerTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FirstCorrectAnswerSchedulesTomorrow()
    {
        var state = Sm2Scheduler.Review(SrsState.New("apple"), 5, Now);

        Assert.Equal(1, state.Repetitions);
        Assert.Equal(1, state.IntervalDays);
        Assert.Equal(Now.AddDays(1), state.DueUtc);
        Assert.Equal(0, state.Lapses);
    }

    [Fact]
    public void SecondCorrectAnswerSchedulesSixDays()
    {
        var state = Sm2Scheduler.Review(SrsState.New("apple"), 5, Now);
        state = Sm2Scheduler.Review(state, 5, Now.AddDays(1));

        Assert.Equal(2, state.Repetitions);
        Assert.Equal(6, state.IntervalDays);
    }

    [Fact]
    public void LaterRepeatsGrowWithEasiness()
    {
        var state = SrsState.New("apple");
        for (var i = 0; i < 3; i++)
        {
            state = Sm2Scheduler.Review(state, 5, Now.AddDays(i));
        }

        Assert.Equal(3, state.Repetitions);
        Assert.True(state.IntervalDays > 6, $"间隔应大于 6 天，实际 {state.IntervalDays}");
        Assert.True(state.EasinessFactor > Sm2Scheduler.DefaultEasiness);
    }

    [Fact]
    public void WrongAnswerResetsAndCountsLapse()
    {
        var state = Sm2Scheduler.Review(SrsState.New("apple"), 5, Now);
        state = Sm2Scheduler.Review(state, 2, Now.AddDays(1));

        Assert.Equal(0, state.Repetitions);
        Assert.Equal(1, state.Lapses);
        Assert.Equal(1, state.IntervalDays);
        Assert.Equal(Now.AddDays(2), state.DueUtc);
        Assert.True(state.EasinessFactor >= Sm2Scheduler.MinimumEasiness);
    }

    [Fact]
    public void LongTermMasteryNeedsThreeRepetitions()
    {
        var state = SrsState.New("apple");
        state = Sm2Scheduler.Review(state, 5, Now);
        Assert.False(Sm2Scheduler.IsLongTermMastered(state));

        state = Sm2Scheduler.Review(state, 5, Now);
        state = Sm2Scheduler.Review(state, 5, Now);
        Assert.True(Sm2Scheduler.IsLongTermMastered(state));
    }

    [Fact]
    public void DueCheckUsesDueDate()
    {
        var state = Sm2Scheduler.Review(SrsState.New("apple"), 5, Now);

        Assert.False(Sm2Scheduler.IsDue(state, Now.AddHours(12)));
        Assert.True(Sm2Scheduler.IsDue(state, Now.AddDays(1)));
    }
}

public class ProgressCalculatorTests
{
    private static ContractSpec Contract(int words = 10, double accuracy = 0.8, int minAnswers = 12) => new()
    {
        Target = ContractTarget.MasteryWords,
        TargetWords = words,
        MinAccuracy = accuracy,
        MinAnswersForAccuracy = minAnswers,
        TargetMinutes = 45,
        MaxDurationMinutes = 240,
    };

    [Fact]
    public void MasteryContractCompletesOnlyWithWordsAccuracyAndVolume()
    {
        var spec = Contract();

        Assert.False(ProgressCalculator.Compute(spec, 10, 12, 9, 600).IsComplete, "正确率不足");
        Assert.False(ProgressCalculator.Compute(spec, 9, 12, 12, 600).IsComplete, "词数不足");
        Assert.False(ProgressCalculator.Compute(spec, 10, 11, 11, 600).IsComplete, "答题量不足");
        Assert.True(ProgressCalculator.Compute(spec, 10, 12, 10, 600).IsComplete);
    }

    [Fact]
    public void PercentNeverReachesOneBeforeCompletion()
    {
        var progress = ProgressCalculator.Compute(Contract(), 10, 11, 10, 600);

        Assert.False(progress.IsComplete);
        Assert.True(progress.Percent < 1.0);
        Assert.True(progress.Percent > 0.9);
    }

    [Fact]
    public void MinutesContractUsesStudiedSeconds()
    {
        var spec = new ContractSpec
        {
            Target = ContractTarget.StudyMinutes,
            TargetMinutes = 30,
            MaxDurationMinutes = 60,
        };

        Assert.False(ProgressCalculator.Compute(spec, 0, 0, 0, 29 * 60).IsComplete);
        Assert.True(ProgressCalculator.Compute(spec, 0, 0, 0, 30 * 60).IsComplete);
    }
}

public class ContractSpecTests
{
    [Fact]
    public void DefaultIsValid()
    {
        Assert.Empty(ContractSpec.Default.Validate(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [Theory]
    [InlineData(1, 0.8, 45, 240)]
    [InlineData(501, 0.8, 45, 240)]
    [InlineData(30, 0.2, 45, 240)]
    [InlineData(30, 0.8, 45, 5)]
    public void OutOfRangeValuesAreRejected(int words, double accuracy, int minutes, int maxDuration)
    {
        var spec = new ContractSpec
        {
            TargetWords = words,
            MinAccuracy = accuracy,
            TargetMinutes = minutes,
            MaxDurationMinutes = maxDuration,
        };

        Assert.NotEmpty(spec.Validate(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void TooManyStudyMinutesIsRejected()
    {
        var spec = new ContractSpec
        {
            Target = ContractTarget.StudyMinutes,
            TargetMinutes = 500,
            MaxDurationMinutes = 600,
        };

        Assert.NotEmpty(spec.Validate(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void ExpiredHardLockEndIsRejected()
    {
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var spec = new ContractSpec { HardLockEndUtc = now.AddDays(-1) };

        Assert.NotEmpty(spec.Validate(now));
    }

    [Fact]
    public void SummaryMentionsGoal()
    {
        Assert.Contains("30", ContractSpec.Default.Summary());
        Assert.Contains("90%", ContractSpec.Default.Summary());
        Assert.Contains("27 / 30", ContractSpec.Default.Summary());
    }
}

public class HmacSignerTests
{
    [Fact]
    public void SignAndVerifyRoundTrip()
    {
        var signer = new HmacSigner(HmacSigner.NewKey());
        var signature = signer.Sign("hello");

        Assert.NotEmpty(signature);
        Assert.Equal(signature.ToUpperInvariant(), signature);
        Assert.True(signer.Verify("hello", signature));
        Assert.False(signer.Verify("hell0", signature));
        Assert.False(signer.Verify("hello", null));
    }

    [Fact]
    public void DifferentKeysProduceDifferentSignatures()
    {
        var a = new HmacSigner(HmacSigner.NewKey());
        var b = new HmacSigner(HmacSigner.NewKey());

        Assert.False(a.Verify("payload", b.Sign("payload")));
    }

    [Fact]
    public void ShortKeyIsRejected()
    {
        Assert.Throws<ArgumentException>(() => new HmacSigner(new byte[4]));
    }
}

public class Base32AndChallengeTests
{
    [Fact]
    public void Base32RoundTrips()
    {
        var data = new byte[] { 0, 1, 2, 250, 251, 252, 17, 99 };
        var text = Base32.Encode(data);

        Assert.DoesNotContain("=", text);
        Assert.True(Base32.TryDecode(text, out var back));
        Assert.Equal(data, back);
    }

    [Fact]
    public void Base32NormalizeStripsSeparators()
    {
        Assert.Equal("ABCDEF", Base32.Normalize("ab cd-ef"));
    }

    [Fact]
    public void ChallengeCodeRoundTrip()
    {
        var id = Guid.Parse("1a2b3c4d-1111-2222-3333-444455556666");
        var nonce = new byte[10];
        nonce[0] = 7;
        nonce[9] = 9;
        var issued = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);

        var code = ChallengeCodec.Create(id, nonce, issued);

        Assert.True(ChallengeCodec.TryParse(code, out var parts));
        Assert.Equal(ChallengeCodec.SessionShort(id), parts.SessionShort);
        Assert.Equal(issued.ToUnixTimeSeconds(), parts.IssuedUnix);
        Assert.Equal(Base32.Encode(nonce), parts.NonceBase32);
    }

    [Fact]
    public void ChallengeCodeToleratesSpacingAndLowercase()
    {
        var id = Guid.NewGuid();
        var code = ChallengeCodec.Create(id, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, DateTimeOffset.UtcNow);
        var messy = " " + code.ToLowerInvariant().Replace(".", " . ", StringComparison.Ordinal) + " ";

        Assert.True(ChallengeCodec.TryParse(messy, out _));
        Assert.Equal(code, ChallengeCodec.Normalize(messy));
    }

    [Fact]
    public void GarbageIsNotAChallenge()
    {
        Assert.False(ChallengeCodec.TryParse("SL1.NOPE", out _));
        Assert.False(ChallengeCodec.TryParse("hello", out _));
        Assert.False(ChallengeCodec.TryParse("", out _));
    }

    [Fact]
    public void FormattedCodeIsGroupedForReading()
    {
        var code = ChallengeCodec.Create(Guid.NewGuid(), new byte[] { 9, 9 }, DateTimeOffset.UtcNow);
        var formatted = ChallengeCodec.FormatForReading(code);

        Assert.Contains(" ", formatted);
        Assert.Equal(code, ChallengeCodec.Normalize(formatted));
    }
}

public class EcdsaKeyTests
{
    [Fact]
    public void SignatureVerifiesAndTamperingFails()
    {
        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
        const string payload = "SL1.1234ABCD.KKKKKKKK.1760000000";

        var signature = EcdsaKeys.SignPayload(privatePem, payload);

        Assert.True(EcdsaKeys.VerifyPayload(publicPem, payload, signature));
        Assert.False(EcdsaKeys.VerifyPayload(publicPem, payload + "x", signature));
    }

    [Fact]
    public void AnotherKeyCannotVerify()
    {
        var (privatePem, _) = EcdsaKeys.GenerateP256();
        var (_, otherPublic) = EcdsaKeys.GenerateP256();

        var signature = EcdsaKeys.SignPayload(privatePem, "payload");

        Assert.False(EcdsaKeys.VerifyPayload(otherPublic, "payload", signature));
    }

    [Fact]
    public void PemLooksAreRecognized()
    {
        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();

        Assert.True(EcdsaKeys.LooksLikePrivateKey(privatePem));
        Assert.True(EcdsaKeys.LooksLikePublicKey(publicPem));
        Assert.False(EcdsaKeys.LooksLikePublicKey(privatePem));
        Assert.Equal(16, EcdsaKeys.Fingerprint(publicPem).Length);
    }

    [Fact]
    public void PemSurvivesLineEndingChanges()
    {
        var (_, publicPem) = EcdsaKeys.GenerateP256();
        var normalized = EcdsaKeys.Normalize(publicPem.Replace("\n", "\r\n", StringComparison.Ordinal));

        Assert.True(EcdsaKeys.LooksLikePublicKey(normalized));
    }
}

public class VocabImporterTests
{
    [Fact]
    public void CsvWithChineseHeadersWorks()
    {
        const string csv = "单词,音标,释义,例句,等级\n" +
                           "abandon,/əˈbændən/,放弃,He abandoned the plan.,CET6\n" +
                           "ability,/əˈbɪləti/,能力,She has the ability to lead.,CET6\n";

        var result = VocabImporter.ImportText(csv, "test.csv");

        Assert.False(result.HasErrors);
        Assert.Equal(2, result.Cards.Count);
        Assert.Equal("abandon", result.Cards[0].Id);
        Assert.Equal("/əˈbændən/", result.Cards[0].Phonetic);
        Assert.Equal("放弃", result.Cards[0].Meaning);
        Assert.Equal("He abandoned the plan.", result.Cards[0].ExampleEn);
    }

    [Fact]
    public void DuplicateWordsAreDroppedAndMissingMeaningIsAnError()
    {
        const string csv = "word,meaning\n" +
                           "apple,苹果\n" +
                           "Apple,苹果（重复）\n" +
                           "banana,\n";

        var result = VocabImporter.ImportText(csv, "dup.csv");

        Assert.Single(result.Cards);
        Assert.Equal(1, result.Duplicates);
        Assert.True(result.HasErrors);
        Assert.Contains(result.Issues, i => i.IsError);
    }

    [Fact]
    public void TxtWithoutHeaderKeepsTheFirstWordAndMeaningPunctuation()
    {
        const string text = "abandon v. 放弃, 抛弃\r\n\r\nlook up\t查阅\r\n"
            + "ambiguous：模棱两可的\r\naccumulate,积累\r\naid | 帮助\r\n"
            + "adapt - 适应\r\n";

        var result = VocabImporter.ImportText(text, "词表.TXT");

        Assert.False(result.HasErrors);
        Assert.Equal(6, result.TotalRows);
        Assert.Equal(new[] { "abandon", "look up", "ambiguous", "accumulate", "aid", "adapt" }, result.Cards.Select(card => card.Word));
        Assert.Equal(new[] { "v. 放弃, 抛弃", "查阅", "模棱两可的", "积累", "帮助", "适应" }, result.Cards.Select(card => card.Meaning));
    }

    [Fact]
    public void RankedTxtSeparatesPhoneticAndMeaningAndSkipsEntriesWithoutDefinitions()
    {
        const string text = "# COCA 词频表 #1–#5000\n# 共 3 词\n\n"
            + "the\t[ðə]\tart. 指已提到的人或物\t#1\n"
            + "supreme\t\t\t#1627\n"
            + "abandon\t[null]\t放弃；抛弃\t#3000";

        var result = VocabImporter.ImportText(text, "coca.txt");

        Assert.False(result.HasErrors);
        Assert.Equal(3, result.TotalRows);
        Assert.Equal("[ðə]", result.Cards[0].Phonetic);
        Assert.Equal("art. 指已提到的人或物", result.Cards[0].Meaning);
        Assert.Equal(string.Empty, result.Cards[1].Phonetic);
        Assert.Contains(result.Issues, issue => !issue.IsError && issue.Line == 5);
    }

    [Fact]
    public void TxtReportsActualLineNumbersAndKeepsFirstDuplicate()
    {
        var result = VocabImporter.ImportText("\uFEFF\r\napple 苹果\r\nAPPLE 重复\r\n\r\nbanana", ".txt");

        Assert.Equal("苹果", Assert.Single(result.Cards).Meaning);
        Assert.Equal(1, result.Duplicates);
        Assert.Contains(result.Issues, issue => !issue.IsError && issue.Line == 3);
        Assert.Contains(result.Issues, issue => issue.IsError && issue.Line == 5 && issue.Message.Contains("缺少释义"));
    }

    [Theory]
    [InlineData(65001)]
    [InlineData(54936)]
    public void TxtFileWithTabularHeaderPreservesTheAdditionalFields(int codePage)
    {
        var path = Path.Combine(Path.GetTempPath(), $"studylock-import-{Guid.NewGuid():N}.txt");
        var encoding = codePage == 65001 ? new System.Text.UTF8Encoding(true)
            : System.Text.CodePagesEncodingProvider.Instance.GetEncoding(codePage)!;

        try
        {
            File.WriteAllText(path, "单词\t音标\t释义\t例句\nability\t/əˈbɪləti/\t能力\tShe has the ability to lead.", encoding);
            var result = VocabImporter.ImportFile(path);

            Assert.False(result.HasErrors);
            var card = Assert.Single(result.Cards);
            Assert.Equal("能力", card.Meaning);
            Assert.EndsWith("bɪləti/", card.Phonetic);
            Assert.Equal("She has the ability to lead.", card.ExampleEn);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void JsonArrayIsSupported()
    {
        const string json = """
            [
              { "word": "abandon", "meaning": "放弃", "phonetic": "/əˈbændən/" },
              { "word": "ability", "meaning": "能力" }
            ]
            """;

        var result = VocabImporter.ImportText(json, "test.json");

        Assert.False(result.HasErrors);
        Assert.Equal(2, result.Cards.Count);
    }
}

public class TimeGuardTests
{
    private static readonly DateTimeOffset Base = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FirstObservationNeverReportsAnomaly()
    {
        var guard = new TimeGuard(Base);
        Assert.Null(guard.Observe(Base, 1000));
    }

    [Fact]
    public void WallClockRollbackIsDetected()
    {
        var guard = new TimeGuard(Base);
        guard.Observe(Base, 1000);

        var anomaly = guard.Observe(Base.AddMinutes(-10), 2000);

        Assert.NotNull(anomaly);
        Assert.Equal(ClockAnomalyKind.RolledBack, anomaly!.Kind);
        Assert.True(anomaly.IsTamper);
    }

    [Fact]
    public void SmallDriftIsTolerated()
    {
        var guard = new TimeGuard(Base);
        guard.Observe(Base, 1000);

        Assert.Null(guard.Observe(Base.AddMinutes(-1), 2000));
        Assert.Null(guard.Observe(Base.AddMinutes(1), 3000));
    }

    [Fact]
    public void NetworkSampleOverridesWildWallClock()
    {
        var guard = new TimeGuard(Base);
        guard.ApplyNetworkSample(Base, 1000);

        var safe = guard.SafeNow(Base.AddHours(-5), 5000);

        Assert.True(Math.Abs((safe - Base.AddSeconds(4)).TotalSeconds) < 2, $"safe={safe:O}");
    }

    [Fact]
    public void NetworkSampleDetectsForwardJump()
    {
        var guard = new TimeGuard(Base);
        guard.ApplyNetworkSample(Base, 1000);
        guard.Observe(Base, 1000);

        var anomaly = guard.Observe(Base.AddHours(3), 5000);

        Assert.NotNull(anomaly);
        Assert.Equal(ClockAnomalyKind.JumpedForward, anomaly!.Kind);
    }
}