using System.Security.Cryptography;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;
using StudyLock.Core.Security;
using StudyLock.Engine.Guard;
using StudyLock.Engine.Security;
using StudyLock.Engine.Storage;

namespace StudyLock.Tests;

/// <summary>v4 强制模式：码格式、监督人登记、任务包校验、目标与结束日期规则。</summary>
public sealed class ForcedModeTests
{
    // ---------- 码的编解码 ----------

    [Fact]
    public void InvitationsDefaultToSevenDaysAndHonorRequestedValidity()
    {
        using var fixture = new GuardEngineFixture();

        var byDefault = fixture.Engine.CreateInvitation(new InviteRequest { Role = KeyRole.Supervisor });
        var defaultDays = (byDefault.ExpiresUtc - fixture.Clock.UtcNow).TotalDays;
        Assert.InRange(defaultDays, 6.9, 7.1);

        var shortLived = fixture.Engine.CreateInvitation(new InviteRequest { Role = KeyRole.Publisher, ValidityDays = 1 });
        Assert.InRange((shortLived.ExpiresUtc - fixture.Clock.UtcNow).TotalDays, 0.9, 1.1);

        var tooLong = fixture.Engine.CreateInvitation(new InviteRequest { Role = KeyRole.Supervisor, ValidityDays = 999 });
        Assert.InRange((tooLong.ExpiresUtc - fixture.Clock.UtcNow).TotalDays, 29.9, 30.1);

        Assert.Contains("30 天", tooLong.Instructions);
    }

    [Fact]
    public void ExpiredInvitationCannotRegister()
    {
        using var fixture = new GuardEngineFixture();
        var invite = fixture.Engine.CreateInvitation(new InviteRequest { Role = KeyRole.Supervisor, ValidityDays = 1 });
        Assert.True(InvitationCodec.TryParse(invite.Code, out var invitation, out var parseError), parseError);

        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
        var confirmation = new Confirmation
        {
            InviteId = invitation!.InviteId,
            Device = invitation.Device,
            Nonce = invitation.Nonce,
            Role = invitation.Role,
            Name = "老王",
            PublicKeyPem = publicPem,
            IssuedUtc = fixture.Clock.UtcNow,
        };
        var code = ConfirmationCodec.Create(confirmation, privatePem);

        fixture.Clock.Advance(TimeSpan.FromDays(2));

        var exception = Assert.Throws<GuardException>(() =>
            fixture.Engine.RegisterInvitation(new RegisterInviteRequest { Code = code }));
        Assert.Equal("invite_expired", exception.Code);
    }
    [Fact]
    public void TaskCodeRoundTripsAndRejectsTampering()
    {
        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
        var package = new TaskPackage
        {
            Issuer = EcdsaKeys.Fingerprint(publicPem),
            Device = "DEVICE-1",
            Version = 3,
            ValidFrom = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
            ValidTo = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
            Words = 30,
            Accuracy = 0.8,
            IssuedUtc = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero),
        };

        var code = TaskCodec.Create(package, privatePem);
        Assert.True(TaskCodec.TryParse(code, out var envelope, out var error), error);
        Assert.NotNull(envelope);
        Assert.Equal(30, envelope!.Package.Words);
        Assert.Equal("DEVICE-1", envelope.Package.Device);
        Assert.True(TaskCodec.Verify(envelope, publicPem));

        // 改掉签名里的一个字节：格式仍然对，但验签必须失败。
        var tampered = TamperSignature(code);
        Assert.True(TaskCodec.TryParse(tampered, out var tamperedEnvelope, out _));
        Assert.False(TaskCodec.Verify(tamperedEnvelope!, publicPem));
    }

    [Fact]
    public void ConfirmationCodeRoundTripsAndCarriesPublicKey()
    {
        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
        var invitation = new Invitation
        {
            InviteId = Guid.NewGuid().ToString("N"),
            Device = "DEVICE-2",
            Role = KeyRole.Supervisor,
            Nonce = Base32.Encode(RandomNumberGenerator.GetBytes(10)),
            CreatedUtc = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero),
            ExpiresUtc = new DateTimeOffset(2026, 5, 2, 12, 0, 0, TimeSpan.Zero),
        };

        var confirmation = new Confirmation
        {
            InviteId = invitation.InviteId,
            Device = invitation.Device,
            Nonce = invitation.Nonce,
            Role = invitation.Role,
            Name = "老王",
            PublicKeyPem = publicPem,
            IssuedUtc = new DateTimeOffset(2026, 5, 1, 12, 5, 0, TimeSpan.Zero),
        };

        var code = ConfirmationCodec.Create(confirmation, privatePem);
        Assert.True(
            ConfirmationCodec.TryParse(code, out var parsed, out var signedText, out var signature, out var error),
            error);
        Assert.Equal("老王", parsed!.Name);
        Assert.Equal(KeyRole.Supervisor, parsed.Role);
        Assert.Equal(publicPem.Trim(), EcdsaKeys.Normalize(parsed.PublicKeyPem).Trim());
        Assert.True(EcdsaKeys.VerifyPayload(parsed.PublicKeyPem, signedText!, signature));
    }

    [Fact]
    public void WebPageJsonShapeIsAcceptedByServer()
    {
        // 网页里是 JS 手工拼的 JSON：camelCase 键、枚举小写字符串、时间带 Z。
        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
        var pemJson = System.Text.Json.JsonSerializer.Serialize(publicPem);
        var json = "{\"inviteId\":\"ABC123\",\"device\":\"DEV-1\",\"nonce\":\"KKKKKKKK\",\"role\":\"supervisor\"," +
                   "\"name\":\"老王\",\"publicKeyPem\":" + pemJson + ",\"issuedUtc\":\"2026-05-01T04:05:06.000Z\"}";

        var payload = Base64Url.Encode(System.Text.Encoding.UTF8.GetBytes(json));
        var signedText = "SLC1." + payload;
        var signature = EcdsaKeys.SignPayload(privatePem, signedText);
        var code = signedText + "." + signature;

        Assert.True(ConfirmationCodec.TryParse(code, out var confirmation, out var parsedSigned, out var parsedSignature, out var error), error);
        Assert.Equal("ABC123", confirmation!.InviteId);
        Assert.Equal(KeyRole.Supervisor, confirmation.Role);
        Assert.Equal(new DateTimeOffset(2026, 5, 1, 4, 5, 6, TimeSpan.Zero), confirmation.IssuedUtc);
        Assert.True(EcdsaKeys.VerifyPayload(publicPem, parsedSigned!, parsedSignature));
    }
    [Fact]
    public void UnlockResponseRoundTripsAndSignsNormalizedChallenge()
    {
        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
        var challenge = ChallengeCodec.Create(
            Guid.NewGuid(),
            RandomNumberGenerator.GetBytes(10),
            new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

        // 用户从聊天软件粘过来时经常带空格和破折号。
        var messy = ChallengeCodec.FormatForReading(challenge).Replace(" ", " - ");
        var response = UnlockResponseCodec.Create(messy, privatePem);

        Assert.True(UnlockResponseCodec.TryParse(response, out var parsedChallenge, out var signature));
        Assert.Equal(ChallengeCodec.Normalize(challenge), parsedChallenge);
        Assert.True(EcdsaKeys.VerifyPayload(publicPem, parsedChallenge!, signature));
    }

    [Fact]
    public void RawP1363SignatureFromWebCryptoIsAccepted()
    {
        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
        const string payload = "SL1.ABCD1234.KKKKKKKK.1764000000";
        Assert.True(Base64Url.TryDecode(EcdsaKeys.SignPayload(privatePem, payload), out var signature));

        // Windows 上 .NET 的 ECDsa 输出就是裸 r||s；Linux/OpenSSL 下是 DER。
        // 两种都转成裸签名再验一次，确保浏览器 WebCrypto 的格式一定被接受。
        var raw = signature!.Length == 64 ? signature : DerSignatureToRaw(signature);
        Assert.Equal(64, raw.Length);
        Assert.True(EcdsaKeys.VerifyPayload(publicPem, payload, Base64Url.Encode(raw)));
    }

    private static byte[] DerSignatureToRaw(byte[] der)
    {
        var offset = 2; // 0x30 + 短格式长度
        var r = ReadInteger(der, ref offset);
        var s = ReadInteger(der, ref offset);
        var raw = new byte[64];
        r.CopyTo(raw, 32 - r.Length);
        s.CopyTo(raw, 64 - s.Length);
        return raw;
    }

    private static byte[] ReadInteger(byte[] der, ref int offset)
    {
        Assert.Equal(0x02, der[offset]);
        var length = der[offset + 1];
        var value = der.AsSpan(offset + 2, length).ToArray();
        offset += 2 + length;
        while (value.Length > 32 && value[0] == 0)
        {
            value = value[1..];
        }

        return value;
    }

    // ---------- 引擎规则 ----------

    [Fact]
    public void ForcedModeCannotBeEnabledWithoutSupervisor()
    {
        using var fixture = new GuardEngineFixture();
        var exception = Assert.Throws<GuardException>(() => fixture.Engine.EnableForcedMode(new ForcedModeEnableRequest
        {
            EndDateUtc = fixture.Clock.UtcNow.AddDays(10),
        }));
        Assert.Equal("no_supervisor", exception.Code);
    }

    [Fact]
    public void InvitationRegistrationRejectsWrongDeviceAndTamperedSignature()
    {
        using var fixture = new GuardEngineFixture();
        var invite = fixture.Engine.CreateInvitation(new InviteRequest { Role = KeyRole.Supervisor, Name = "老王" });
        Assert.True(InvitationCodec.TryParse(invite.Code, out var invitation, out var error), error);

        var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
        var confirmation = new Confirmation
        {
            InviteId = invitation!.InviteId,
            Device = "SOME-OTHER-DEVICE",
            Nonce = invitation.Nonce,
            Role = invitation.Role,
            Name = "老王",
            PublicKeyPem = publicPem,
            IssuedUtc = fixture.Clock.UtcNow,
        };
        confirmation.Nonce = invitation.Nonce + "X";
        var wrongNonce = Assert.Throws<GuardException>(() =>
            fixture.Engine.RegisterInvitation(new RegisterInviteRequest
            {
                Code = ConfirmationCodec.Create(confirmation, privatePem),
            }));
        Assert.Equal("invite_mismatch", wrongNonce.Code);

        confirmation.Nonce = invitation.Nonce;
        var goodCode = ConfirmationCodec.Create(confirmation, privatePem);
        var badSignature = Assert.Throws<GuardException>(() =>
            fixture.Engine.RegisterInvitation(new RegisterInviteRequest { Code = TamperSignature(goodCode) }));
        Assert.Equal("signature_invalid", badSignature.Code);

        var registered = fixture.Engine.RegisterInvitation(new RegisterInviteRequest { Code = goodCode });
        Assert.True(registered.Ok, registered.Message);
        Assert.Equal(1, fixture.Engine.ForcedStatus().SupervisorCount);
        Assert.Single(fixture.Engine.RegisteredKeys());
    }

    [Fact]
    public void SupervisorSignatureUnlocksAndPublisherSignatureDoesNot()
    {
        using var publisherFixture = new GuardEngineFixture();
        var publisherPrivate = RegisterKey(publisherFixture, KeyRole.Publisher, out _);
        RegisterKey(publisherFixture, KeyRole.Supervisor, out _);
        publisherFixture.Engine.StartSession(new StartSessionRequest { TrainingMode = true, TargetWords = 5 });
        var publisherChallenge = publisherFixture.Engine.CreateCloseChallenge();
        var publisherResponse = UnlockResponseCodec.Create(publisherChallenge.ChallengeCode, publisherPrivate);
        var rejected = Assert.Throws<GuardException>(() =>
            publisherFixture.Engine.SubmitCloseResponse(new CloseSubmitRequest
            {
                SessionId = publisherChallenge.SessionId,
                ResponseCode = publisherResponse,
                Reason = "发布者尝试解锁",
            }));
        Assert.Equal("signature_invalid", rejected.Code);
        Assert.Contains("发布者", rejected.Message);

        using var fixture = new GuardEngineFixture();
        var sessionId = StartTrainingSession(fixture);
        var supervisorPrivate = RegisterKey(fixture, KeyRole.Supervisor, out _);
        var challenge = fixture.Engine.CreateCloseChallenge();
        var response = UnlockResponseCodec.Create(challenge.ChallengeCode, supervisorPrivate);

        var result = fixture.Engine.SubmitCloseResponse(new CloseSubmitRequest
        {
            SessionId = challenge.SessionId,
            ResponseCode = response,
            Reason = "真的撑不住了",
        });

        Assert.True(result.Released, result.Message);
        Assert.Contains("记了一次违约", result.Message);

        var stored = fixture.Store.GetSession(sessionId);
        Assert.NotNull(stored);
        Assert.Equal(SessionStatus.EmergencyReleased, stored!.Status);
        Assert.Contains(fixture.Store.ListViolations(10), v => v.Kind == ViolationKind.EmergencyExitUsed);
        Assert.False(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
    }

    [Fact]
    public void MixedTaskSharesItsPassLineWithPreviewAndRequiresActiveStudyAfterPassing()
    {
        using var fixture = new GuardEngineFixture();
        var privateKey = RegisterKey(fixture, KeyRole.Supervisor, out var publicKey);
        Import(fixture, privateKey, EcdsaKeys.Fingerprint(publicKey), fixture.Engine.DeviceId, version: 1,
            words: 30, accuracy: 0.95, minutes: 5);
        var request = new ForcedModeEnableRequest { EndDateUtc = fixture.Clock.UtcNow.AddDays(2), UseWindow = false };
        fixture.Engine.EnableForcedMode(request);

        var planned = Assert.IsType<ContractSpec>(fixture.Engine.Bootstrap().PlannedContract);
        Assert.Equal(29, planned.RequiredCorrectAnswers(planned.TargetWords));
        Assert.Equal(5, planned.EffectiveStudyMinutes);
        var view = fixture.Engine.StartSession(new StartSessionRequest { UseLearningDefaults = true });
        var sessionId = view.Session.Id;
        Assert.Equal(29, view.Test.PassLine);

        for (var i = 0; i < 60 && !view.Test.Available; i++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            var answer = fixture.Engine.Answer(new AnswerRequest
            {
                SessionId = sessionId,
                CardId = view.Card!.Id,
                Quality = 5,
                ReactionMs = 900,
            });
            Assert.True(answer.Accepted, answer.RejectedReason);
            view = fixture.Engine.View();
        }

        Assert.True(view.Test.Available, view.Test.Reason);
        Assert.Equal(30, view.Test.Reviewed);
        var plan = StartPlan();
        Assert.Equal(29, plan.PassLine);
        Assert.False(AnswerQuestion(plan.Questions[0], correct: false).Finished);
        Assert.True(AnswerQuestion(plan.Questions[1], correct: false).Failed);

        for (var i = 0; i < 10 && fixture.Engine.View().Test.WrongToReview > 0; i++)
        {
            var review = fixture.Engine.View();
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(fixture.Engine.Answer(new AnswerRequest
            {
                SessionId = sessionId,
                CardId = review.Card!.Id,
                Quality = 5,
                ReactionMs = 900,
            }).Accepted);
        }

        var retest = StartPlan();
        TestAnswerResult? last = null;
        for (var i = 0; i < retest.Total; i++)
        {
            last = AnswerQuestion(retest.Questions[i], correct: retest.Questions[i].CardId != plan.Questions[0].CardId);
        }

        Assert.NotNull(last);
        Assert.True(last.Passed);
        Assert.False(last.SessionCompleted);
        Assert.Equal(300, last.State.StudySecondsRemaining);
        Assert.False(fixture.Engine.View().Test.Available);
        Assert.True(fixture.Engine.View().IsLocked);

        var stats = fixture.Engine.Stats();
        Assert.Equal(30, stats.RetestAnswered);
        Assert.Equal(29, stats.RetestCorrect);
        Assert.Contains(stats.FrequentlyMissed, word => word.Misses == 2);

        for (var i = 0; i < 60; i++)
        {
            fixture.Engine.Heartbeat(new HeartbeatRequest { SessionId = sessionId, IdleSeconds = 0 });
            fixture.Clock.Advance(TimeSpan.FromSeconds(5));
            fixture.Engine.Tick();
        }

        Assert.True(fixture.Engine.Bootstrap().TodayCompleted);
        Assert.False(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
        Assert.True(fixture.Engine.ForcedStatus().ModeEnabled);

        TestPlan StartPlan()
        {
            fixture.Engine.StartTest(new TestStartRequest { SessionId = sessionId });
            return JsonDefaults.Deserialize<TestPlan>(fixture.Session().TestQuestionsJson!)!;
        }

        TestAnswerResult AnswerQuestion(TestQuestion question, bool correct)
        {
            var answer = fixture.Engine.AnswerTest(new TestAnswerRequest
            {
                SessionId = sessionId,
                QuestionId = question.Id,
                OptionIndex = correct ? question.CorrectIndex : question.CorrectIndex == 0 ? 1 : 0,
                Spelling = correct ? question.Answer : "incorrect",
            });
            Assert.True(answer.Accepted, answer.RejectedReason);
            return answer;
        }
    }

    [Fact]
    public void RegisteringSupervisorLocksOnlyWhenTheDailyTaskOrExtraStudyStarts()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Options.StartAppOnLock = true;
        fixture.Options.ArmLimitMinutes = 10;
        fixture.Options.DailyWords = 3;
        fixture.Options.Schedule.Enabled = true;
        fixture.Options.Schedule.StartTime = "20:00";
        fixture.Options.Schedule.EndTime = "22:00";

        RegisterKey(fixture, KeyRole.Publisher, out _);
        Assert.False(fixture.Engine.ForcedStatus().ModeEnabled);
        RegisterKey(fixture, KeyRole.Supervisor, out _);
        Assert.True(fixture.Engine.ForcedStatus().ModeEnabled);
        Assert.False(fixture.Engine.Bootstrap().HasActiveSession);
        Assert.Null(fixture.Engine.ForcedStatus().EndDateUtc);
        fixture.Store.SetMetaTime("lock.hard_end", fixture.Clock.UtcNow.AddMinutes(1));

        var oldWindow = fixture.Clock.UtcNow.ToLocalTime().Date.AddDays(1).AddHours(21);
        fixture.Clock.Advance(new DateTimeOffset(oldWindow) - fixture.Clock.UtcNow);
        fixture.Engine.Tick();
        Assert.False(fixture.Engine.Bootstrap().HasActiveSession);

        var request = new StartSessionRequest { UseLearningDefaults = true };
        var daily = fixture.Engine.StartSession(request);
        Assert.True(daily.IsLocked);
        Assert.Equal(600_000, fixture.Engine.Bootstrap().ArmRemainingMs);
        GuardEngineTests.FinishWordSession(fixture, daily);
        Assert.True(fixture.Engine.Bootstrap().TodayCompleted);
        Assert.False(fixture.Engine.Bootstrap().Locked);

        var extra = fixture.Engine.StartSession(new StartSessionRequest { ExtraNewWords = 1 });
        Assert.True(extra.IsLocked);
        GuardEngineTests.FinishWordSession(fixture, extra);

        var review = fixture.Engine.StartSession(new StartSessionRequest { RepeatDailyTask = true });
        Assert.False(review.IsLocked);
        GuardEngineTests.FinishWordSession(fixture, review);

        fixture.Clock.Advance(TimeSpan.FromDays(1));
        fixture.Engine.Tick();
        Assert.False(fixture.Engine.Bootstrap().HasActiveSession);
        Assert.True(fixture.Engine.StartSession(request).IsLocked);
        fixture.Clock.Advance(TimeSpan.FromMinutes(10));
        fixture.Engine.Tick();
        Assert.False(fixture.Engine.Bootstrap().Locked);
        Assert.True(fixture.Engine.ForcedStatus().ModeEnabled);
    }

    [Fact]
    public void EnabledModeCanBeClosedWithASupervisorSignatureBeforeAnySessionStarts()
    {
        using var fixture = new GuardEngineFixture();
        var supervisor = RegisterKey(fixture, KeyRole.Supervisor, out _);
        var publisher = RegisterKey(fixture, KeyRole.Publisher, out _);
        var now = fixture.Clock.UtcNow;
        var request = new ForcedModeEnableRequest
        {
            EndDateUtc = now.AddDays(4),
            UseWindow = true,
            StartTime = "20:00",
            EndTime = "22:00",
            Days = [2, 4],
        };
        var status = fixture.Engine.EnableForcedMode(request);
        Assert.True(status.ModeEnabled);
        Assert.False(fixture.Engine.Bootstrap().HasActiveSession);
        Assert.Null(status.Schedule);
        Assert.True(fixture.Engine.EnableForcedMode(request).ModeEnabled);

        var challenge = fixture.Engine.CreateCloseChallenge();
        var invalid = new CloseSubmitRequest
        {
            SessionId = challenge.SessionId,
            ResponseCode = UnlockResponseCodec.Create(challenge.ChallengeCode, publisher),
        };
        Assert.Equal("signature_invalid", Assert.Throws<GuardException>(() => fixture.Engine.SubmitCloseResponse(invalid)).Code);
        Assert.True(fixture.Engine.ForcedStatus().ModeEnabled);

        var authorized = new CloseSubmitRequest
        {
            SessionId = challenge.SessionId,
            ResponseCode = UnlockResponseCodec.Create(challenge.ChallengeCode, supervisor),
        };
        Assert.True(fixture.Engine.SubmitCloseResponse(authorized).Released);
        Assert.False(fixture.Engine.ForcedStatus().ModeEnabled);
        Assert.Equal(1, fixture.Engine.Stats().Violations);
        Assert.Throws<GuardException>(() => fixture.Engine.SubmitCloseResponse(authorized));

        fixture.Clock.Advance(TimeSpan.FromDays(1));
        fixture.Engine.Tick();
        Assert.False(fixture.Engine.ForcedStatus().ModeEnabled);
        Assert.True(fixture.Engine.EnableForcedMode(request).ModeEnabled);
    }

    [Fact]
    public void RevokingTheLastSupervisorClosesTheSessionEvenWithAPublisher()
    {
        using var fixture = new GuardEngineFixture();
        var privateKey = RegisterKey(fixture, KeyRole.Supervisor, out var publicKey);
        RegisterKey(fixture, KeyRole.Publisher, out _);
        var request = new ForcedModeEnableRequest { EndDateUtc = fixture.Clock.UtcNow.AddDays(3), UseWindow = false };
        fixture.Engine.EnableForcedMode(request);
        var session = fixture.Engine.StartSession(new StartSessionRequest { UseLearningDefaults = true });

        var code = KeyRevokeCodec.Create(new KeyRevokeTicket
        {
            Issuer = EcdsaKeys.Fingerprint(publicKey),
            Device = fixture.Engine.DeviceId,
            Role = KeyRole.Supervisor,
            Nonce = "last-supervisor-with-publisher",
            IssuedUtc = fixture.Clock.UtcNow,
        }, privateKey);
        var revoked = fixture.Engine.RevokeKey(new RevokeKeyRequest { Code = code });
        Assert.True(revoked.Disarmed);
        Assert.False(revoked.NoKeysLeft);
        Assert.Equal(SessionStatus.AutoReleased, fixture.Store.GetSession(session.Session.Id)!.Status);
        Assert.Equal(0, fixture.Engine.Stats().Violations);

        fixture.Clock.Advance(TimeSpan.FromDays(1));
        fixture.Engine.Tick();
        Assert.False(fixture.Engine.Bootstrap().Armed);
        Assert.Equal("no_supervisor", Assert.Throws<GuardException>(() => fixture.Engine.EnableForcedMode(request)).Code);
        Assert.Single(fixture.Engine.RegisteredKeys(), key => key.Role == KeyRole.Publisher);

        RegisterKey(fixture, KeyRole.Supervisor, out _);
        Assert.True(fixture.Engine.EnableForcedMode(request).ModeEnabled);
    }

    [Fact]
    public void RestartPausesAnOlderForcedModeWithNoRemainingSupervisors()
    {
        using var fixture = new GuardEngineFixture();
        RegisterKey(fixture, KeyRole.Supervisor, out _);
        RegisterKey(fixture, KeyRole.Publisher, out _);
        fixture.Engine.EnableForcedMode(new ForcedModeEnableRequest
        {
            EndDateUtc = fixture.Clock.UtcNow.AddDays(2),
            UseWindow = false,
        });
        var sessionId = fixture.Engine.StartSession(new StartSessionRequest { UseLearningDefaults = true }).Session.Id;
        var publishers = fixture.Engine.RegisteredKeys().Where(key => key.Role == KeyRole.Publisher).ToList();
        fixture.Store.SetMeta("forced.keys", JsonDefaults.Serialize(publishers));
        fixture.Engine.Dispose();

        var store = new SqliteStore(fixture.Paths);
        using var restored = new GuardEngine(fixture.Paths, fixture.Options, store,
            new PlainFileSecretStore(fixture.Paths.HmacKeyFile), fixture.Clock, logger: null, launcher: new NullAppLauncher());
        restored.Start();

        Assert.False(restored.Bootstrap().Armed);
        Assert.Equal(SessionStatus.AutoReleased, store.GetSession(sessionId)!.Status);
        Assert.Single(restored.RegisteredKeys(), key => key.Role == KeyRole.Publisher);
        Assert.Equal(0, restored.Stats().Violations);
    }

    [Fact]
    public void ATaskSpecificDeckOverridesTheChoiceForThatSessionOnly()
    {
        using var fixture = new GuardEngineFixture();
        var supervisor = RegisterKey(fixture, KeyRole.Supervisor, out var publicKey);
        var decks = fixture.Engine.Decks();
        var selected = decks.Single(deck => deck.Name == "托福雅思词汇");
        var task = decks.Single(deck => deck.Name == "六级词汇");
        fixture.Engine.SelectDeck(new DeckSelectionRequest { DeckId = selected.Id });
        Import(fixture, supervisor, EcdsaKeys.Fingerprint(publicKey), fixture.Engine.DeviceId,
            version: 1, deckId: task.Id);

        fixture.Arm();
        Assert.Equal(task.Name, fixture.Engine.Bootstrap().PlannedDeckName);
        Assert.Equal(task.Id, fixture.Engine.StartSession(new StartSessionRequest { UseLearningDefaults = true }).Session.DeckId);
        Assert.Equal(selected.Id, fixture.Engine.Decks().Single(deck => deck.IsSelected).Id);
    }

    [Fact]
    public void ACustomDeckReferencedByAnUnexpiredTaskCannotBeDeleted()
    {
        using var fixture = new GuardEngineFixture();
        var supervisor = RegisterKey(fixture, KeyRole.Supervisor, out var publicKey);
        var deck = fixture.Engine.ImportDeck(new DeckImportRequest
        {
            DeckName = "Task words",
            FileName = "words.txt",
            CardsJson = "abandon 放弃\nambiguous 模棱两可\nanticipate 预料",
        });
        Import(fixture, supervisor, EcdsaKeys.Fingerprint(publicKey), fixture.Engine.DeviceId,
            version: 1, words: 3, deckId: deck.Id);

        var request = new DeckDeleteRequest { DeckId = deck.Id };
        var error = Assert.Throws<GuardException>(() => fixture.Engine.DeleteDeck(request));
        Assert.Equal("deck_in_task", error.Code);

        fixture.Clock.Advance(TimeSpan.FromDays(31));
        Assert.True(fixture.Engine.DeleteDeck(request).Ok);
    }

    [Fact]
    public void TaskImportRejectsReplayAndOtherDevices()
    {
        using var fixture = new GuardEngineFixture();
        var supervisorPrivate = RegisterKey(fixture, KeyRole.Supervisor, out var supervisorPublic);
        var issuer = EcdsaKeys.Fingerprint(supervisorPublic);

        var first = Import(fixture, supervisorPrivate, issuer, fixture.Engine.DeviceId, version: 1);
        Assert.True(first.Ok, first.Message);
        Assert.Contains("20", first.GoalDescription);

        var replay = Assert.Throws<GuardException>(() =>
            Import(fixture, supervisorPrivate, issuer, fixture.Engine.DeviceId, version: 1));
        Assert.Equal("task_replay", replay.Code);

        var otherDevice = Assert.Throws<GuardException>(() =>
            Import(fixture, supervisorPrivate, issuer, "ANOTHER-DEVICE", version: 2));
        Assert.Equal("device_mismatch", otherDevice.Code);

        var second = Import(fixture, supervisorPrivate, issuer, fixture.Engine.DeviceId, version: 2);
        Assert.True(second.Ok, second.Message);
        var tasks = fixture.Engine.ForcedStatus().Tasks;
        Assert.Contains(tasks, t => t.Version == 2);
    }

    [Fact]
    public void SelfGoalCannotBeReducedOnceArmed()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Engine.SetSelfGoal(new SelfGoalRequest { Words = 30, Accuracy = 0.8 });
        RegisterKey(fixture, KeyRole.Supervisor, out _);
        fixture.Engine.EnableForcedMode(new ForcedModeEnableRequest
        {
            EndDateUtc = fixture.Clock.UtcNow.AddDays(14),
        });

        var reduced = Assert.Throws<GuardException>(() =>
            fixture.Engine.SetSelfGoal(new SelfGoalRequest { Words = 10, Accuracy = 0.8 }));
        Assert.Equal("goal_reduced", reduced.Code);

        var raised = fixture.Engine.SetSelfGoal(new SelfGoalRequest { Words = 40, Accuracy = 0.85 });
        Assert.Equal(40, raised.Words);
    }

    [Fact]
    public void OrdinaryLearningWorksWithoutSupervisorRegistration()
    {
        using var fixture = new GuardEngineFixture();
        fixture.Options.DailyWords = 3;
        fixture.Options.StartAppOnLock = true;
        var daily = fixture.Engine.StartSession(new StartSessionRequest { UseLearningDefaults = true });
        Assert.False(daily.IsLocked);
        Assert.True(fixture.Session().StudyWithoutLock);
        GuardEngineTests.FinishWordSession(fixture, daily);
        Assert.True(fixture.Engine.Bootstrap().TodayCompleted);
        Assert.Equal(3, fixture.Store.GetCardStates(daily.Session.DeckId).Count);
    }

    [Fact]
    public void ForcedStatusListsPendingInvitesAndKeys()
    {
        using var fixture = new GuardEngineFixture();
        var before = fixture.Engine.ForcedStatus();
        Assert.Empty(before.PendingInvites);
        Assert.Empty(before.Keys);
        Assert.Equal(fixture.Engine.DeviceId, before.DeviceId);

        RegisterKey(fixture, KeyRole.Supervisor, out _);
        var after = fixture.Engine.ForcedStatus();
        Assert.Empty(after.PendingInvites);
        Assert.Single(after.Keys);
        Assert.Equal("监督人", after.Keys[0].RoleText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SupervisorUnlockTicketReleasesTheLockOnlyOnce(bool includeFingerprint)
    {
        using var fixture = new GuardEngineFixture();
        var privatePem = RegisterKey(fixture, KeyRole.Supervisor, out var publicPem);
        fixture.Arm();

        var sessionId = fixture.Engine.StartSession(new StartSessionRequest()).Session.Id;
        var now = fixture.Clock.UtcNow;
        var code = UnlockTicketCodec.Create(
            new UnlockTicket
            {
                Issuer = includeFingerprint ? EcdsaKeys.Fingerprint(publicPem) : string.Empty,
                Device = fixture.Engine.DeviceId,
                Sequence = 1,
                IssuedUtc = now,
                ValidUntilUtc = now.AddDays(30),
                Note = "考试前给的",
            },
            privatePem);

        var result = fixture.Engine.UnlockWithTicket(new UnlockTicketRequest { Code = code });
        Assert.True(result.Released);
        Assert.Equal(1, result.Sequence);
        Assert.False(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
        Assert.Equal(SessionStatus.EmergencyReleased, fixture.Store.GetSession(sessionId)!.Status);
        Assert.Equal(1, fixture.Engine.Stats().Violations);

        var reused = Assert.Throws<GuardException>(() =>
            fixture.Engine.UnlockWithTicket(new UnlockTicketRequest { Code = code }));
        Assert.Equal("unlock_code_used", reused.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PublisherUnlockTicketCannotRelease(bool includeFingerprint)
    {
        using var fixture = new GuardEngineFixture();
        var publisherPrivate = RegisterKey(fixture, KeyRole.Publisher, out var publisherPublic);
        RegisterKey(fixture, KeyRole.Supervisor, out _);
        fixture.Arm();

        var now = fixture.Clock.UtcNow;
        var code = UnlockTicketCodec.Create(
            new UnlockTicket
            {
                Issuer = includeFingerprint ? EcdsaKeys.Fingerprint(publisherPublic) : string.Empty,
                Device = fixture.Engine.DeviceId,
                Sequence = 7,
                IssuedUtc = now,
            },
            publisherPrivate);

        var exception = Assert.Throws<GuardException>(() =>
            fixture.Engine.UnlockWithTicket(new UnlockTicketRequest { Code = code }));
        Assert.Equal("signature_invalid", exception.Code);
        Assert.Contains("发布者", exception.Message);
        Assert.True(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
    }

    [Fact]
    public void UnlockTicketIsBoundToDeviceAndExpiry()
    {
        using var fixture = new GuardEngineFixture();
        var privatePem = RegisterKey(fixture, KeyRole.Supervisor, out var publicPem);
        fixture.Arm();
        var now = fixture.Clock.UtcNow;
        var issuer = EcdsaKeys.Fingerprint(publicPem);

        var wrongDevice = UnlockTicketCodec.Create(
            new UnlockTicket { Issuer = issuer, Device = "SOMEOTHERDEVICE", Sequence = 2, IssuedUtc = now },
            privatePem);
        var deviceError = Assert.Throws<GuardException>(() =>
            fixture.Engine.UnlockWithTicket(new UnlockTicketRequest { Code = wrongDevice }));
        Assert.Equal("device_mismatch", deviceError.Code);

        var expired = UnlockTicketCodec.Create(
            new UnlockTicket
            {
                Issuer = issuer,
                Device = fixture.Engine.DeviceId,
                Sequence = 3,
                IssuedUtc = now.AddDays(-10),
                ValidUntilUtc = now.AddDays(-1),
            },
            privatePem);
        var expiredError = Assert.Throws<GuardException>(() =>
            fixture.Engine.UnlockWithTicket(new UnlockTicketRequest { Code = expired }));
        Assert.Equal("unlock_code_expired", expiredError.Code);
        Assert.True(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
    }

    // ---------- 小工具 ----------

    /// <summary>把签名段解出来改一个字节再编回去：不依赖 base64 末位填充，结果稳定。</summary>
    private static string TamperSignature(string code)
    {
        var parts = code.Split('.');
        Assert.True(Base64Url.TryDecode(parts[^1], out var signature));
        signature![8] ^= 0x5A;
        parts[^1] = Base64Url.Encode(signature);
        return string.Join('.', parts);
    }

    private static string StartTrainingSession(GuardEngineFixture fixture)
    {
        var view = fixture.Engine.StartSession(new StartSessionRequest { TrainingMode = true, TargetWords = 5 });
        return view.Session.Id;
    }

    // ---------- 解除码（SLD1） ----------

[Fact]
public void RevokeCodeMustBeSignedByTheKeyItRemoves()
{
    using var fixture = new GuardEngineFixture();
    var supervisorPrivate = RegisterKey(fixture, KeyRole.Supervisor, out var supervisorPublic);
    var publisherPrivate = RegisterKey(fixture, KeyRole.Publisher, out _);

    var ticket = new KeyRevokeTicket
    {
        Issuer = EcdsaKeys.Fingerprint(supervisorPublic),
        Device = fixture.Engine.DeviceId,
        Role = KeyRole.Supervisor,
        Nonce = "n-1",
        IssuedUtc = fixture.Clock.UtcNow,
        Note = "毕业了",
    };

    var wrongSigner = Assert.Throws<GuardException>(() => fixture.Engine.RevokeKey(new RevokeKeyRequest
    {
        Code = KeyRevokeCodec.Create(ticket, publisherPrivate),
    }));
    Assert.Equal("signature_invalid", wrongSigner.Code);

    var result = fixture.Engine.RevokeKey(new RevokeKeyRequest
    {
        Code = KeyRevokeCodec.Create(ticket, supervisorPrivate),
    });

    Assert.Equal(KeyRoleText.Describe(KeyRole.Supervisor), result.Role);
    Assert.Equal(0, result.RemainingSameRole);
    Assert.False(result.NoKeysLeft);
    Assert.True(result.Disarmed);
    Assert.False(fixture.Engine.ForcedStatus().ModeEnabled);
    Assert.Single(fixture.Engine.ForcedStatus().Keys, k => k.RoleText == KeyRoleText.Describe(KeyRole.Publisher));
    Assert.DoesNotContain(fixture.Engine.ForcedStatus().Keys, k => k.RoleText == KeyRoleText.Describe(KeyRole.Supervisor));
}

[Fact]
public void RevokeCodeBindsDeviceAndCannotBeReplayed()
{
    using var fixture = new GuardEngineFixture();
    var supervisorPrivate = RegisterKey(fixture, KeyRole.Supervisor, out var supervisorPublic);
    RegisterKey(fixture, KeyRole.Supervisor, out _);

    var ticket = new KeyRevokeTicket
    {
        Issuer = EcdsaKeys.Fingerprint(supervisorPublic),
        Device = fixture.Engine.DeviceId,
        Role = KeyRole.Supervisor,
        Nonce = "n-2",
        IssuedUtc = fixture.Clock.UtcNow,
    };
    ticket.Device = "SOME-OTHER-DEVICE";
    var wrongDevice = Assert.Throws<GuardException>(() => fixture.Engine.RevokeKey(new RevokeKeyRequest
    {
        Code = KeyRevokeCodec.Create(ticket, supervisorPrivate),
    }));
    Assert.Equal("device_mismatch", wrongDevice.Code);

    ticket.Device = fixture.Engine.DeviceId;
    var code = KeyRevokeCodec.Create(ticket, supervisorPrivate);
    var ok = fixture.Engine.RevokeKey(new RevokeKeyRequest { Code = code });
    Assert.Equal(1, ok.RemainingSameRole);

    var replay = Assert.Throws<GuardException>(() => fixture.Engine.RevokeKey(new RevokeKeyRequest { Code = code }));
    Assert.Equal("revoke_code_used", replay.Code);
}

[Fact]
public void RevokingTheLastKeyDisarmsForcedMode()
{
    using var fixture = new GuardEngineFixture();
    var supervisorPrivate = RegisterKey(fixture, KeyRole.Supervisor, out var supervisorPublic);

    fixture.Engine.EnableForcedMode(new ForcedModeEnableRequest { EndDateUtc = fixture.Clock.UtcNow.AddDays(2), UseWindow = false });
    fixture.Arm();
    Assert.True(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));

    var ticket = new KeyRevokeTicket
    {
        Issuer = EcdsaKeys.Fingerprint(supervisorPublic),
        Device = fixture.Engine.DeviceId,
        Role = KeyRole.Supervisor,
        Nonce = "n-3",
        IssuedUtc = fixture.Clock.UtcNow,
    };
    var result = fixture.Engine.RevokeKey(new RevokeKeyRequest
    {
        Code = KeyRevokeCodec.Create(ticket, supervisorPrivate),
    });

    Assert.True(result.NoKeysLeft);
    Assert.True(result.Disarmed);
    Assert.False(fixture.Engine.IsArmedNow(fixture.Clock.UtcNow));
    Assert.Contains("自动关闭", result.Message);
}

    [Fact]
    public void WebGeneratedRevokeCodeVerifiesAgainstItsPublicKey()
    {
        // 由 web/revoke.html 的同一套逻辑（WebCrypto P-256 + base64url + camelCase JSON）生成，
        // 用来固定跨实现约定：换实现、换编码、换签名文本都会让这个用例先红。
        const string code = "SLD1.eyJpc3N1ZXIiOiJEODRBQ0VGNDMyNTE5QjE3IiwiZGV2aWNlIjoiVEVTVERFVklDRTAxMjM0NTY3ODlBQkNERUYwMTIzNDUiLCJyb2xlIjoic3VwZXJ2aXNvciIsIm5vbmNlIjoiQUJDREVGMDEyMzQ1Njc4OUFCQ0RFRjAxMjM0NTY3ODkiLCJpc3N1ZWRVdGMiOiIyMDI2LTExLTI4VDA5OjAwOjAwLjAwMFoiLCJub3RlIjoid2ViIOerr-S6kuaTjeS9nOagt-S-iyJ9.U4r66NcvA7aMvE6tDZ4NC1ASsw7GqFywk74tgQfXlww7XquW8PKyAkCVbkimuuB8AbipeRUHmoht0nYCOWmBQQ";

        Assert.True(
            KeyRevokeCodec.TryParse(code, out var ticket, out var signedText, out var signature, out var error),
            error);
        Assert.NotNull(ticket);
        Assert.Equal("D84ACEF432519B17", ticket!.Issuer);
        Assert.Equal("TESTDEVICE0123456789ABCDEF012345", ticket.Device);
        Assert.Equal(KeyRole.Supervisor, ticket.Role);
        Assert.Equal("web 端互操作样例", ticket.Note);
        Assert.True(ticket.Validate(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.FromHours(8))).Count == 0);
        Assert.True(KeyRevokeCodec.Verify(signedText, signature, WebSamplePublicPem));

        // 签名是覆盖 "SLD1.<payload>" 的：只改签名尾部两个字符就应当验不过。
        var tampered = code[..^3] + (code[^3] == 'A' ? "B" : "A") + code[^2..];
        Assert.True(KeyRevokeCodec.TryParse(tampered, out _, out var tamperedText, out var tamperedSignature, out _));
        Assert.False(KeyRevokeCodec.Verify(tamperedText, tamperedSignature, WebSamplePublicPem));
    }

    private const string WebSamplePublicPem = """
-----BEGIN PUBLIC KEY-----
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEpuZf+I34V2TGvWMazD/1/rIt73bN
Uhmj6mMRQCFW6VowJ+bu/gC0zIhNRibfmKDMp8huMRGp3UMISj4a8uLVXg==
-----END PUBLIC KEY-----
""";

    private static string RegisterKey(GuardEngineFixture fixture, KeyRole role, out string publicPem)
    {
        var invite = fixture.Engine.CreateInvitation(new InviteRequest { Role = role, Name = string.Empty });
        Assert.True(InvitationCodec.TryParse(invite.Code, out var invitation, out var error), error);

        var key = EcdsaKeys.GenerateP256();
        publicPem = key.PublicPem;
        var confirmation = new Confirmation
        {
            InviteId = invitation!.InviteId,
            Device = invitation.Device,
            Nonce = invitation.Nonce,
            Role = invitation.Role,
            Name = string.Empty,
            PublicKeyPem = key.PublicPem,
            IssuedUtc = fixture.Clock.UtcNow,
        };

        var result = fixture.Engine.RegisterInvitation(new RegisterInviteRequest
        {
            Code = ConfirmationCodec.Create(confirmation, key.PrivatePem),
        });
        Assert.True(result.Ok, result.Message);
        return key.PrivatePem;
    }

    private static TaskImportResultDto Import(
        GuardEngineFixture fixture,
        string privatePem,
        string issuer,
        string device,
        int version,
        int words = 20,
        double accuracy = 0.8,
        int minutes = 0,
        string? deckId = null)
    {
        var now = fixture.Clock.UtcNow;
        var package = new TaskPackage
        {
            Issuer = issuer,
            Device = device,
            Version = version,
            ValidFrom = now.AddHours(-1),
            ValidTo = now.AddDays(30),
            Words = words,
            Accuracy = accuracy,
            Minutes = minutes,
            DeckId = deckId,
            IssuedUtc = now,
        };

        return fixture.Engine.ImportTask(new TaskImportRequest
        {
            Code = TaskCodec.Create(package, privatePem),
        });
    }
}