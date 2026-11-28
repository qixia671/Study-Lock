using System.Globalization;
using Microsoft.Data.Sqlite;
using StudyLock.Core.Config;
using StudyLock.Core.Models;
using StudyLock.Core.Protocol;
using StudyLock.Core.Srs;

namespace StudyLock.Engine.Storage;

public sealed class DeckRecord
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public List<VocabCard> Cards { get; set; } = new();

    public DateTimeOffset ImportedUtc { get; set; }

    public bool IsBuiltIn { get; set; }
}

/// <summary>会话内单张卡的状态（与全局 SRS 状态分开：会话内连续答对才算"掌握"）。</summary>
public sealed class SessionCardState
{
    public string CardId { get; set; } = string.Empty;

    public int Streak { get; set; }

    public int Seen { get; set; }

    public bool Mastered { get; set; }

    public DateTimeOffset? LastShownUtc { get; set; }

    /// <summary>最近一次作答是否正确，用于安排"错题优先重来"。</summary>
    public bool? LastCorrect { get; set; }
}

public sealed class AnswerRecord
{
    public long Id { get; set; }

    public string SessionId { get; set; } = string.Empty;

    public string CardId { get; set; } = string.Empty;

    public int Quality { get; set; }

    public bool Correct { get; set; }

    public bool Counted { get; set; }

    public DateTimeOffset AtUtc { get; set; }

    public long ReactionMs { get; set; }
}

public sealed record TestAnswerRecord(
    string QuestionId, string DeckId, string CardId, DateTimeOffset AtUtc, int Attempt, bool Correct);

public sealed class ViolationRecord
{
    public long Id { get; set; }

    public ViolationKind Kind { get; set; }

    public string Description { get; set; } = string.Empty;

    public DateTimeOffset AtUtc { get; set; }

    public string? SessionId { get; set; }
}

public sealed class DayRecord
{
    public string Day { get; set; } = string.Empty;

    public long StudiedSeconds { get; set; }

    public int Answered { get; set; }

    public int Correct { get; set; }
}

/// <summary>
/// SQLite 门面。整个文件只有服务（SYSTEM）能读写；
/// 引擎内部用一把异步锁串行化访问，这里不再单独做并发控制。
/// </summary>
public sealed class SqliteStore : IDisposable
{
    private readonly SqliteConnection _connection;

    public SqliteStore(AppPaths paths)
        : this(paths.DatabaseFile)
    {
    }

    public SqliteStore(string databaseFile)
    {
        DatabaseFile = databaseFile;
        var dir = Path.GetDirectoryName(Path.GetFullPath(databaseFile));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databaseFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        };

        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();
        Execute("PRAGMA journal_mode=WAL;");
        Execute("PRAGMA synchronous=FULL;");
        Execute("PRAGMA foreign_keys=ON;");
        Execute("PRAGMA busy_timeout=5000;");
    }

    public string DatabaseFile { get; }

    public void Initialize()
    {
        Execute(Schema);

        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM pragma_table_info('card_states') WHERE name = 'review_stage';";
        if (command.ExecuteScalar() is null)
        {
            Execute("ALTER TABLE card_states ADD COLUMN review_stage INTEGER;");
        }
    }

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS decks (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            cards_json TEXT NOT NULL,
            imported_utc TEXT NOT NULL,
            is_builtin INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS card_states (
            deck_id TEXT NOT NULL,
            card_id TEXT NOT NULL,
            ef REAL NOT NULL,
            interval_days INTEGER NOT NULL,
            reps INTEGER NOT NULL,
            due_utc TEXT,
            last_review_utc TEXT,
            lapses INTEGER NOT NULL DEFAULT 0,
            reviews INTEGER NOT NULL DEFAULT 0,
            mastered INTEGER NOT NULL DEFAULT 0,
            first_seen_utc TEXT,
            review_stage INTEGER,
            PRIMARY KEY (deck_id, card_id)
        );

        CREATE TABLE IF NOT EXISTS sessions (
            id TEXT PRIMARY KEY,
            json TEXT NOT NULL,
            status INTEGER NOT NULL,
            started_utc TEXT NOT NULL,
            ended_utc TEXT,
            deck_id TEXT NOT NULL,
            training INTEGER NOT NULL DEFAULT 0,
            integrity TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_sessions_deck ON sessions(deck_id);
        CREATE INDEX IF NOT EXISTS idx_sessions_status ON sessions(status);
        CREATE INDEX IF NOT EXISTS idx_sessions_started ON sessions(started_utc);

        CREATE TABLE IF NOT EXISTS session_daily_time (
            session_id TEXT NOT NULL,
            day TEXT NOT NULL,
            studied_seconds INTEGER NOT NULL,
            PRIMARY KEY (session_id, day)
        );

        CREATE TABLE IF NOT EXISTS session_cards (
            session_id TEXT NOT NULL,
            card_id TEXT NOT NULL,
            streak INTEGER NOT NULL DEFAULT 0,
            seen INTEGER NOT NULL DEFAULT 0,
            mastered INTEGER NOT NULL DEFAULT 0,
            last_shown_utc TEXT,
            last_correct INTEGER,
            PRIMARY KEY (session_id, card_id)
        );

        CREATE TABLE IF NOT EXISTS answers (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id TEXT NOT NULL,
            card_id TEXT NOT NULL,
            quality INTEGER NOT NULL,
            correct INTEGER NOT NULL,
            counted INTEGER NOT NULL,
            at_utc TEXT NOT NULL,
            reaction_ms INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_answers_session ON answers(session_id);
        CREATE INDEX IF NOT EXISTS idx_answers_at ON answers(at_utc);

        CREATE TABLE IF NOT EXISTS test_answers (
            question_id TEXT PRIMARY KEY,
            deck_id TEXT NOT NULL,
            card_id TEXT NOT NULL,
            at_utc TEXT NOT NULL,
            attempt INTEGER NOT NULL,
            correct INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_test_answers_at ON test_answers(at_utc);

        CREATE TABLE IF NOT EXISTS violations (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            kind INTEGER NOT NULL,
            description TEXT NOT NULL,
            at_utc TEXT NOT NULL,
            session_id TEXT,
            day TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_violations_at ON violations(at_utc);

        CREATE TABLE IF NOT EXISTS daily_stats (
            day TEXT PRIMARY KEY,
            studied_seconds INTEGER NOT NULL DEFAULT 0,
            answered INTEGER NOT NULL DEFAULT 0,
            correct INTEGER NOT NULL DEFAULT 0
        );
        """;

    // ------------------------------------------------------------------ meta

    public string? GetMeta(string key)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetMeta(string key, string? value)
    {
        using var cmd = _connection.CreateCommand();
        if (value is null)
        {
            cmd.CommandText = "DELETE FROM meta WHERE key = $k;";
            cmd.Parameters.AddWithValue("$k", key);
        }
        else
        {
            cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
        }

        cmd.ExecuteNonQuery();
    }

    public DateTimeOffset? GetMetaTime(string key)
    {
        var raw = GetMeta(key);
        return string.IsNullOrWhiteSpace(raw) ? null : ParseTime(raw);
    }

    public void SetMetaTime(string key, DateTimeOffset? value) => SetMeta(key, value?.ToString("O", CultureInfo.InvariantCulture));

    // ------------------------------------------------------------------ decks

    public void UpsertDeck(DeckRecord deck)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO decks(id, name, cards_json, imported_utc, is_builtin)
            VALUES($id, $name, $cards, $imported, $builtin)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                cards_json = excluded.cards_json,
                imported_utc = excluded.imported_utc,
                is_builtin = excluded.is_builtin;
            """;
        cmd.Parameters.AddWithValue("$id", deck.Id);
        cmd.Parameters.AddWithValue("$name", deck.Name);
        cmd.Parameters.AddWithValue("$cards", JsonDefaults.Serialize(deck.Cards));
        cmd.Parameters.AddWithValue("$imported", deck.ImportedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$builtin", deck.IsBuiltIn ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public List<DeckRecord> ListDecks()
    {
        var list = new List<DeckRecord>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, name, cards_json, imported_utc, is_builtin FROM decks ORDER BY is_builtin DESC, name;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadDeck(reader));
        }

        return list;
    }

    public DeckRecord? GetDeck(string id)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, name, cards_json, imported_utc, is_builtin FROM decks WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadDeck(reader) : null;
    }

    private static DeckRecord ReadDeck(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        Name = reader.GetString(1),
        Cards = JsonDefaults.Deserialize<List<VocabCard>>(reader.GetString(2)) ?? [],
        ImportedUtc = ParseTime(reader.GetString(3)),
        IsBuiltIn = reader.GetInt32(4) != 0,
    };

    public bool DeleteDeck(string id)
    {
        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.CommandText = "DELETE FROM decks WHERE id = $id AND is_builtin = 0;";
        if (cmd.ExecuteNonQuery() == 0)
        {
            return false;
        }

        cmd.CommandText = "DELETE FROM card_states WHERE deck_id = $id;";
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    // ------------------------------------------------------------------ 卡片状态

    public Dictionary<string, SrsState> GetCardStates(string deckId)
    {
        var map = new Dictionary<string, SrsState>(StringComparer.OrdinalIgnoreCase);
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT card_id, ef, interval_days, reps, due_utc, last_review_utc, lapses, reviews, review_stage
            FROM card_states WHERE deck_id = $d;
            """;
        cmd.Parameters.AddWithValue("$d", deckId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var state = new SrsState
            {
                CardId = reader.GetString(0),
                EasinessFactor = reader.GetDouble(1),
                IntervalDays = reader.GetInt32(2),
                Repetitions = reader.GetInt32(3),
                DueUtc = reader.IsDBNull(4) ? null : ParseTime(reader.GetString(4)),
                LastReviewedUtc = reader.IsDBNull(5) ? null : ParseTime(reader.GetString(5)),
                Lapses = reader.GetInt32(6),
                TotalReviews = reader.GetInt32(7),
                ReviewStage = reader.IsDBNull(8) ? null : reader.GetInt32(8),
            };
            map[state.CardId] = state;
        }

        return map;
    }

    public void SaveCardState(string deckId, SrsState state, DateTimeOffset firstSeenUtc)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO card_states(deck_id, card_id, ef, interval_days, reps, due_utc, last_review_utc, lapses, reviews, mastered, first_seen_utc, review_stage)
            VALUES($d, $c, $ef, $iv, $rp, $due, $last, $la, $rv, $m, $first, $stage)
            ON CONFLICT(deck_id, card_id) DO UPDATE SET
                ef = excluded.ef,
                interval_days = excluded.interval_days,
                reps = excluded.reps,
                due_utc = excluded.due_utc,
                last_review_utc = excluded.last_review_utc,
                lapses = excluded.lapses,
                reviews = excluded.reviews,
                mastered = excluded.mastered,
                review_stage = excluded.review_stage;
            """;
        cmd.Parameters.AddWithValue("$d", deckId);
        cmd.Parameters.AddWithValue("$c", state.CardId);
        cmd.Parameters.AddWithValue("$ef", state.EasinessFactor);
        cmd.Parameters.AddWithValue("$iv", state.IntervalDays);
        cmd.Parameters.AddWithValue("$rp", state.Repetitions);
        cmd.Parameters.AddWithValue("$due", state.DueUtc?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$last", state.LastReviewedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$la", state.Lapses);
        cmd.Parameters.AddWithValue("$rv", state.TotalReviews);
        cmd.Parameters.AddWithValue("$m", EbbinghausScheduler.IsMastered(state) ? 1 : 0);
        cmd.Parameters.AddWithValue("$stage", (object?)state.ReviewStage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$first", firstSeenUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    public (int Mastered, int Due) DeckCounts(string deckId, DateTimeOffset now)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM card_states WHERE deck_id = $d AND review_stage >= $masteryStage),
              (SELECT COUNT(*) FROM card_states WHERE deck_id = $d AND due_utc IS NOT NULL AND due_utc <= $now);
            """;
        cmd.Parameters.AddWithValue("$d", deckId);
        cmd.Parameters.AddWithValue("$now", now.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$masteryStage", EbbinghausScheduler.MasteryStage);
        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            return (reader.GetInt32(0), reader.GetInt32(1));
        }

        return (0, 0);
    }

    /// <summary>所有卡片中已"长期掌握"的词数（不区分词库）。</summary>
    public int CountMasteredWords()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM card_states WHERE review_stage >= $masteryStage;";
        cmd.Parameters.AddWithValue("$masteryStage", EbbinghausScheduler.MasteryStage);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public int CountAllCards()
    {
        // 词库的卡片本身存在 decks.cards_json 里（card_states 只记录学过的卡），
        // 所以总数必须按词库累加，否则新装环境会显示"0 / 0 词"。
        var total = 0;
        foreach (var deck in ListDecks())
        {
            total += deck.Cards.Count;
        }

        return total;
    }

    // ------------------------------------------------------------------ 会话

    public void SaveSession(StudySession session, TestAnswerRecord? answer = null, IReadOnlyList<(string Day, int Seconds)>? studyTime = null)
    {
        using var transaction = answer is null && studyTime is null ? null : _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO sessions(id, json, status, started_utc, ended_utc, deck_id, training, integrity)
            VALUES($id, $json, $status, $started, $ended, $deck, $training, $integrity)
            ON CONFLICT(id) DO UPDATE SET
                json = excluded.json,
                status = excluded.status,
                ended_utc = excluded.ended_utc,
                integrity = excluded.integrity;
            """;
        cmd.Parameters.AddWithValue("$id", session.Id.ToString("N"));
        cmd.Parameters.AddWithValue("$json", JsonDefaults.Serialize(session));
        cmd.Parameters.AddWithValue("$status", (int)session.Status);
        cmd.Parameters.AddWithValue("$started", session.StartedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$ended", session.EndedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$deck", session.DeckId);
        cmd.Parameters.AddWithValue("$training", session.TrainingMode ? 1 : 0);
        cmd.Parameters.AddWithValue("$integrity", session.Integrity);
        cmd.ExecuteNonQuery();
        if (answer is not null)
        {
            using var insert = _connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO test_answers(question_id, deck_id, card_id, at_utc, attempt, correct)
                VALUES($question, $deck, $card, $at, $attempt, $correct);
                """;
            insert.Parameters.AddWithValue("$question", answer.QuestionId);
            insert.Parameters.AddWithValue("$deck", answer.DeckId);
            insert.Parameters.AddWithValue("$card", answer.CardId);
            insert.Parameters.AddWithValue("$at", answer.AtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$attempt", answer.Attempt);
            insert.Parameters.AddWithValue("$correct", answer.Correct ? 1 : 0);
            insert.ExecuteNonQuery();
        }

        if (studyTime is not null)
        {
            using var addTime = _connection.CreateCommand();
            addTime.Transaction = transaction;
            addTime.CommandText = """
                INSERT INTO session_daily_time(session_id, day, studied_seconds)
                VALUES($session, $day, $seconds)
                ON CONFLICT(session_id, day) DO UPDATE SET
                    studied_seconds = studied_seconds + excluded.studied_seconds;
                """;
            addTime.Parameters.AddWithValue("$session", session.Id.ToString("N"));
            var dayParam = addTime.Parameters.Add("$day", SqliteType.Text);
            var timeParam = addTime.Parameters.Add("$seconds", SqliteType.Integer);
            foreach (var entry in studyTime)
            {
                dayParam.Value = entry.Day;
                timeParam.Value = entry.Seconds;
                addTime.ExecuteNonQuery();
            }
        }

        transaction?.Commit();
    }

    public List<(string DeckId, string CardId, int Misses, int Retests, int RetestCorrect)> TestReviewCounts(
        DateTimeOffset start, DateTimeOffset end)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT deck_id, card_id, SUM(1 - correct), SUM(attempt > 1), SUM(attempt > 1 AND correct = 1)
            FROM test_answers
            WHERE at_utc >= $start AND at_utc <= $end
            GROUP BY deck_id, card_id;
            """;
        command.Parameters.AddWithValue("$start", start.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$end", end.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        var counts = new List<(string DeckId, string CardId, int Misses, int Retests, int RetestCorrect)>();
        while (reader.Read())
        {
            counts.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
        }

        return counts;
    }

    public StudySession? GetSession(string id)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT json FROM sessions WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        var json = cmd.ExecuteScalar() as string;
        return json is null ? null : JsonDefaults.Deserialize<StudySession>(json);
    }

    public StudySession? GetOpenSession()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT json FROM sessions WHERE status = $s ORDER BY started_utc DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("$s", (int)SessionStatus.Active);
        var json = cmd.ExecuteScalar() as string;
        return json is null ? null : JsonDefaults.Deserialize<StudySession>(json);
    }

    public List<StudySession> ListSessions(int limit = 50)
    {
        var list = new List<StudySession>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT json FROM sessions ORDER BY started_utc DESC LIMIT $n;";
        cmd.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 500));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var s = JsonDefaults.Deserialize<StudySession>(reader.GetString(0));
            if (s is not null)
            {
                list.Add(s);
            }
        }

        return list;
    }

    public List<StudySession> ListWaitingReleaseSessions()
    {
        return ListSessions(200).Where(s => s.ReleaseState == ReleaseState.Waiting).ToList();
    }

    // ------------------------------------------------------------------ 会话卡片

    public Dictionary<string, SessionCardState> GetSessionCards(string sessionId)
    {
        var map = new Dictionary<string, SessionCardState>(StringComparer.OrdinalIgnoreCase);
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT card_id, streak, seen, mastered, last_shown_utc, last_correct FROM session_cards WHERE session_id = $s;";
        cmd.Parameters.AddWithValue("$s", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            map[reader.GetString(0)] = new SessionCardState
            {
                CardId = reader.GetString(0),
                Streak = reader.GetInt32(1),
                Seen = reader.GetInt32(2),
                Mastered = reader.GetInt32(3) != 0,
                LastShownUtc = reader.IsDBNull(4) ? null : ParseTime(reader.GetString(4)),
                LastCorrect = reader.IsDBNull(5) ? null : reader.GetInt32(5) != 0,
            };
        }

        return map;
    }

    public void SaveSessionCard(string sessionId, SessionCardState state)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session_cards(session_id, card_id, streak, seen, mastered, last_shown_utc, last_correct)
            VALUES($s, $c, $streak, $seen, $mastered, $shown, $correct)
            ON CONFLICT(session_id, card_id) DO UPDATE SET
                streak = excluded.streak,
                seen = excluded.seen,
                mastered = excluded.mastered,
                last_shown_utc = excluded.last_shown_utc,
                last_correct = excluded.last_correct;
            """;
        cmd.Parameters.AddWithValue("$s", sessionId);
        cmd.Parameters.AddWithValue("$c", state.CardId);
        cmd.Parameters.AddWithValue("$streak", state.Streak);
        cmd.Parameters.AddWithValue("$seen", state.Seen);
        cmd.Parameters.AddWithValue("$mastered", state.Mastered ? 1 : 0);
        cmd.Parameters.AddWithValue("$shown", state.LastShownUtc?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$correct", state.LastCorrect is null ? DBNull.Value : state.LastCorrect.Value ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public int CountSessionMastered(string sessionId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM session_cards WHERE session_id = $s AND mastered = 1;";
        cmd.Parameters.AddWithValue("$s", sessionId);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------ 答题记录

    public void AddAnswer(AnswerRecord answer)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO answers(session_id, card_id, quality, correct, counted, at_utc, reaction_ms)
            VALUES($s, $c, $q, $correct, $counted, $at, $rx);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$s", answer.SessionId);
        cmd.Parameters.AddWithValue("$c", answer.CardId);
        cmd.Parameters.AddWithValue("$q", answer.Quality);
        cmd.Parameters.AddWithValue("$correct", answer.Correct ? 1 : 0);
        cmd.Parameters.AddWithValue("$counted", answer.Counted ? 1 : 0);
        cmd.Parameters.AddWithValue("$at", answer.AtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$rx", answer.ReactionMs);
        answer.Id = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public List<AnswerRecord> ListAnswers(string sessionId)
    {
        var list = new List<AnswerRecord>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, session_id, card_id, quality, correct, counted, at_utc, reaction_ms FROM answers WHERE session_id = $s ORDER BY id;";
        cmd.Parameters.AddWithValue("$s", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new AnswerRecord
            {
                Id = reader.GetInt64(0),
                SessionId = reader.GetString(1),
                CardId = reader.GetString(2),
                Quality = reader.GetInt32(3),
                Correct = reader.GetInt32(4) != 0,
                Counted = reader.GetInt32(5) != 0,
                AtUtc = ParseTime(reader.GetString(6)),
                ReactionMs = reader.GetInt64(7),
            });
        }

        return list;
    }

    // ------------------------------------------------------------------ 违约

    public long AddViolation(ViolationKind kind, string description, DateTimeOffset atUtc, string? sessionId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO violations(kind, description, at_utc, session_id, day)
            VALUES($k, $desc, $at, $sid, $day);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$k", (int)kind);
        cmd.Parameters.AddWithValue("$desc", description);
        cmd.Parameters.AddWithValue("$at", atUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$sid", sessionId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$day", atUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public int CountViolations()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM violations;";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public List<ViolationRecord> ListViolations(int limit = 50)
    {
        var list = new List<ViolationRecord>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, kind, description, at_utc, session_id FROM violations ORDER BY id DESC LIMIT $n;";
        cmd.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 500));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ViolationRecord
            {
                Id = reader.GetInt64(0),
                Kind = (ViolationKind)reader.GetInt32(1),
                Description = reader.GetString(2),
                AtUtc = ParseTime(reader.GetString(3)),
                SessionId = reader.IsDBNull(4) ? null : reader.GetString(4),
            });
        }

        return list;
    }

    // ------------------------------------------------------------------ 每日统计

    public void AddDailyStats(string day, long studiedSeconds, int answered, int correct)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO daily_stats(day, studied_seconds, answered, correct)
            VALUES($d, $s, $a, $c)
            ON CONFLICT(day) DO UPDATE SET
                studied_seconds = studied_seconds + excluded.studied_seconds,
                answered = answered + excluded.answered,
                correct = correct + excluded.correct;
            """;
        cmd.Parameters.AddWithValue("$d", day);
        cmd.Parameters.AddWithValue("$s", studiedSeconds);
        cmd.Parameters.AddWithValue("$a", answered);
        cmd.Parameters.AddWithValue("$c", correct);
        cmd.ExecuteNonQuery();
    }

    public List<DayRecord> ListDailyStats(int days = 14)
    {
        var list = new List<DayRecord>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT day, studied_seconds, answered, correct FROM daily_stats ORDER BY day DESC LIMIT $n;";
        cmd.Parameters.AddWithValue("$n", Math.Clamp(days, 1, 400));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new DayRecord
            {
                Day = reader.GetString(0),
                StudiedSeconds = reader.GetInt64(1),
                Answered = reader.GetInt32(2),
                Correct = reader.GetInt32(3),
            });
        }

        return list;
    }

    public List<DayStatDto> ReadDeckDailyProgress(string deckId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            WITH deck_sessions AS (
                SELECT id, json, started_utc, ended_utc FROM sessions WHERE deck_id = $deck
            ), learning AS (
                SELECT date(a.at_utc, 'localtime') AS day,
                    COUNT(DISTINCT a.card_id COLLATE NOCASE) AS words, COUNT(*) AS answered, SUM(a.correct) AS correct
                FROM deck_sessions s JOIN answers a ON a.session_id = s.id
                WHERE a.counted = 1
                GROUP BY date(a.at_utc, 'localtime')
            ), timed AS (
                SELECT t.day, t.studied_seconds AS seconds
                FROM deck_sessions s JOIN session_daily_time t ON t.session_id = s.id
                UNION ALL
                SELECT date(COALESCE(s.ended_utc, s.started_utc), 'localtime'),
                    MAX(0, COALESCE(json_extract(s.json, '$.studiedSeconds'), 0) - COALESCE((
                        SELECT SUM(t.studied_seconds) FROM session_daily_time t WHERE t.session_id = s.id
                    ), 0))
                FROM deck_sessions s
            ), totals AS (
                SELECT day, SUM(seconds) AS seconds FROM timed WHERE seconds > 0 GROUP BY day
            ), days AS (
                SELECT day FROM learning UNION SELECT day FROM totals
            )
            SELECT days.day, COALESCE(l.words, 0), COALESCE(l.answered, 0),
                COALESCE(l.correct, 0), COALESCE(t.seconds, 0)
            FROM days LEFT JOIN learning l ON l.day = days.day LEFT JOIN totals t ON t.day = days.day
            WHERE days.day IS NOT NULL ORDER BY days.day;
            """;
        command.Parameters.AddWithValue("$deck", deckId);
        using var reader = command.ExecuteReader();
        var daily = new List<DayStatDto>();
        while (reader.Read())
        {
            daily.Add(new DayStatDto
            {
                Date = reader.GetString(0),
                StudiedWords = reader.GetInt32(1),
                Answered = reader.GetInt32(2),
                Correct = reader.GetInt32(3),
                StudiedSeconds = reader.GetInt64(4),
            });
        }

        return daily;
    }

    public (int Total, int Completed, int Abandoned) CountDeckSessions(string deckId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), COALESCE(SUM(status = $completed), 0), COALESCE(SUM(status = $abandoned), 0)
            FROM sessions WHERE deck_id = $deck;
            """;
        command.Parameters.AddWithValue("$deck", deckId);
        command.Parameters.AddWithValue("$completed", (int)SessionStatus.Completed);
        command.Parameters.AddWithValue("$abandoned", (int)SessionStatus.Abandoned);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)) : (0, 0, 0);
    }

    // ------------------------------------------------------------------ 工具

    private void Execute(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static DateTimeOffset ParseTime(string raw)
        => DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public void Dispose() => _connection.Dispose();
}