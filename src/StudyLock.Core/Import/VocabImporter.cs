using System.Text;
using System.Text.Json;
using StudyLock.Core.Models;

namespace StudyLock.Core.Import;

/// <summary>导入过程中的一条问题记录（带行号，方便用户修改词表）。</summary>
public sealed record ImportIssue(int Line, bool IsError, string Message)
{
    public override string ToString() => Line <= 0 ? Message
        : IsError ? $"第 {Line} 行：{Message}" : $"第 {Line} 行（已忽略）：{Message}";
}

public sealed class ImportResult
{
    public List<VocabCard> Cards { get; } = new();

    public List<ImportIssue> Issues { get; } = new();

    public int TotalRows { get; set; }

    public int Duplicates { get; set; }

    public bool HasErrors => Issues.Any(i => i.IsError);

    public string Summary()
    {
        var sb = new StringBuilder();
        sb.Append($"可导入 {Cards.Count} 个词");
        if (Duplicates > 0)
        {
            sb.Append($"，重复 {Duplicates} 个");
        }

        var errors = Issues.Count(i => i.IsError);
        if (errors > 0)
        {
            sb.Append($"，错误 {errors} 条");
        }

        return sb.ToString();
    }
}

/// <summary>
/// 词库导入支持 TXT、CSV（逗号或制表符分隔）和 JSON。
/// 只做格式校验，不判断释义是否正确——词库内容由使用者负责。
/// </summary>
public static class VocabImporter
{
    public const int MaxRows = 20000;

    public const int MaxWordLength = 64;

    public const int MaxMeaningLength = 300;

    private const string TextSeparators = ",，:：|";
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly string[] WordKeys = { "word", "单词", "词汇", "英文", "term" };
    private static readonly string[] PhoneticKeys = { "phonetic", "音标", "ipa", "pronunciation" };
    private static readonly string[] MeaningKeys = { "meaning", "释义", "中文", "意思", "translation", "definition" };
    private static readonly string[] ExampleKeys = { "example", "例句", "sentence", "example_en" };
    private static readonly string[] ExampleZhKeys = { "example_zh", "例句翻译", "例句中文", "examplecn", "example_cn" };
    private static readonly string[] LevelKeys = { "level", "等级", "级别" };
    private static readonly string[] TagKeys = { "tags", "标签", "tag" };

    public static ImportResult ImportFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            var missing = new ImportResult();
            missing.Issues.Add(new ImportIssue(0, true, $"文件不存在：{path}"));
            return missing;
        }

        return ImportText(ReadFileText(path), path);
    }

    public static string ReadFileText(string path)
    {
        if (!HasExtension(path, ".txt"))
        {
            return File.ReadAllText(path);
        }

        try
        {
            return File.ReadAllText(path, StrictUtf8);
        }
        catch (DecoderFallbackException) when (CodePagesEncodingProvider.Instance.GetEncoding(
            54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) is { } gb18030)
        {
            return File.ReadAllText(path, gb18030);
        }
    }

    public static ImportResult ImportText(string text, string? fileNameHint = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            var empty = new ImportResult();
            empty.Issues.Add(new ImportIssue(0, true, "文件内容为空。"));
            return empty;
        }

        var trimmed = text.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        var looksJson = trimmed.StartsWith('[') || trimmed.StartsWith('{');
        if (looksJson || HasExtension(fileNameHint, ".json"))
        {
            return FromJson(trimmed);
        }

        if (HasExtension(fileNameHint, ".txt"))
        {
            return FromPlainText(text.TrimStart('\uFEFF'));
        }

        var result = FromCsv(trimmed);
        if (result.Cards.Count == 0 && result.Issues.Count > 0)
        {
            // CSV 解析不出来时再试一次 JSON，避免用户把 JSON 存成 .csv。
            var asJson = FromJson(trimmed);
            if (asJson.Cards.Count > 0)
            {
                return asJson;
            }
        }

        return result;
    }

    private static bool HasExtension(string? fileName, string extension) =>
        fileName?.EndsWith(extension, StringComparison.OrdinalIgnoreCase) == true;

    // ---------------------------------------------------------------- TXT

    private static ImportResult FromPlainText(string text)
    {
        var result = new ImportResult();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(text);
        var lineNumber = 0;
        var firstEntry = true;
        var ranked = false;
        while (reader.ReadLine() is { } raw)
        {
            lineNumber++;
            var line = raw.Trim(' ', '\u3000');
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("# ", StringComparison.Ordinal))
            {
                continue;
            }

            var (word, meaning) = SplitEntry(line);
            string? phonetic = null;
            if (firstEntry)
            {
                firstEntry = false;
                ranked = IsRankedEntry(line.Split('\t'));
                var header = ranked ? null : ParseCsv(line).FirstOrDefault();
                if (header is not null)
                {
                    var columns = MapHeader(header);
                    if (columns.ContainsKey("word") && columns.ContainsKey("meaning"))
                    {
                        return FromCsv(line + "\n" + reader.ReadToEnd());
                    }
                }

                if (WordKeys.Contains(NormalizeHeader(word)) && MeaningKeys.Contains(NormalizeHeader(meaning)))
                {
                    continue;
                }
            }

            if (result.Cards.Count >= MaxRows)
            {
                result.Issues.Add(new ImportIssue(lineNumber, true, $"超过单次导入上限 {MaxRows} 条，后面的内容已忽略。"));
                break;
            }

            result.TotalRows++;
            if (ranked)
            {
                var fields = line.Split('\t');
                if (!IsRankedEntry(fields))
                {
                    result.Issues.Add(new ImportIssue(lineNumber, true, "词频表每行应包含单词、音标、释义和排名（以 Tab 分隔）。"));
                    continue;
                }

                word = fields[0];
                phonetic = fields[1].Trim() == "[null]" ? null : fields[1];
                meaning = fields[2];
                if (string.IsNullOrWhiteSpace(meaning) || word.Contains('\uFFFD'))
                {
                    result.Issues.Add(new ImportIssue(lineNumber, false, $"「{word}」缺少可用的单词或释义。"));
                    continue;
                }
            }

            var card = BuildCard(key => key switch
            {
                "word" => word,
                "meaning" => meaning,
                "phonetic" => phonetic,
                _ => null,
            }, result, lineNumber, seen);
            if (card is not null)
            {
                result.Cards.Add(card);
            }
        }

        if (result.TotalRows == 0)
        {
            result.Issues.Add(new ImportIssue(0, true, "词表里没有词条。"));
        }

        return result;
    }

    private static bool IsRankedEntry(string[] fields)
    {
        if (fields.Length != 4)
        {
            return false;
        }

        var rank = fields[3].Trim();
        return rank.Length > 1 && rank[0] == '#' && rank[1..].All(char.IsAsciiDigit);
    }

    private static (string Word, string Meaning) SplitEntry(string line)
    {
        var tab = line.IndexOf('\t');
        if (tab >= 0)
        {
            return (line[..tab], line[(tab + 1)..]);
        }

        var wordEnd = 0;
        while (wordEnd < line.Length && !char.IsWhiteSpace(line[wordEnd]) && !TextSeparators.Contains(line[wordEnd]))
        {
            wordEnd++;
        }

        var meaning = line[wordEnd..].TrimStart();
        if (meaning.Length > 0 && TextSeparators.Contains(meaning[0]))
        {
            meaning = meaning[1..];
        }
        else if (meaning.Length > 1 && meaning[0] is '-' or '–' or '—' && char.IsWhiteSpace(meaning[1]))
        {
            meaning = meaning[1..];
        }

        return (line[..wordEnd], meaning);
    }

    // ---------------------------------------------------------------- CSV

    public static ImportResult FromCsv(string text)
    {
        var result = new ImportResult();
        var rows = ParseCsv(text);
        if (rows.Count == 0)
        {
            result.Issues.Add(new ImportIssue(0, true, "没有解析到任何行。"));
            return result;
        }

        var header = rows[0];
        var map = MapHeader(header);
        if (!map.ContainsKey("word"))
        {
            result.Issues.Add(new ImportIssue(1, true, "表头里找不到 word（或“单词”）列。"));
            return result;
        }

        if (!map.ContainsKey("meaning"))
        {
            result.Issues.Add(new ImportIssue(1, true, "表头里找不到 meaning（或“释义”）列。"));
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < rows.Count; i++)
        {
            if (result.Cards.Count >= MaxRows)
            {
                result.Issues.Add(new ImportIssue(i + 1, true, $"超过单次导入上限 {MaxRows} 条，后面的内容已忽略。"));
                break;
            }

            var row = rows[i];
            if (row.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            result.TotalRows++;
            var line = i + 1;
            var card = BuildCard(
                key => map.TryGetValue(key, out var idx) && idx < row.Length ? row[idx] : null,
                result,
                line,
                seen);
            if (card is not null)
            {
                result.Cards.Add(card);
            }
        }

        return result;
    }

    private static Dictionary<string, int> MapHeader(IReadOnlyList<string> header)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < header.Count; i++)
        {
            var name = NormalizeHeader(header[i]);
            if (WordKeys.Contains(name))
            {
                map.TryAdd("word", i);
            }
            else if (PhoneticKeys.Contains(name))
            {
                map.TryAdd("phonetic", i);
            }
            else if (MeaningKeys.Contains(name))
            {
                map.TryAdd("meaning", i);
            }
            else if (ExampleZhKeys.Contains(name))
            {
                map.TryAdd("example_zh", i);
            }
            else if (ExampleKeys.Contains(name))
            {
                map.TryAdd("example", i);
            }
            else if (LevelKeys.Contains(name))
            {
                map.TryAdd("level", i);
            }
            else if (TagKeys.Contains(name))
            {
                map.TryAdd("tags", i);
            }
        }

        return map;
    }

    private static string NormalizeHeader(string raw)
        => raw.Trim().Trim('\uFEFF').Replace(" ", string.Empty).ToLowerInvariant();

    private static List<string[]> ParseCsv(string text)
    {
        // 制表符分隔和逗号分隔都支持：看第一行哪个多。
        var firstLineEnd = text.IndexOf('\n');
        var firstLine = firstLineEnd >= 0 ? text[..firstLineEnd] : text;
        var delimiter = firstLine.Count(c => c == '\t') > firstLine.Count(c => c == ',') ? '\t' : ',';

        var rows = new List<string[]>();
        var current = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inQuotes = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    current.Add(field.ToString());
                    field.Clear();
                    rows.Add(current.ToArray());
                    current.Clear();
                    break;
                default:
                    if (c == delimiter)
                    {
                        current.Add(field.ToString());
                        field.Clear();
                    }
                    else
                    {
                        field.Append(c);
                    }

                    break;
            }
        }

        if (field.Length > 0 || current.Count > 0)
        {
            current.Add(field.ToString());
            rows.Add(current.ToArray());
        }

        // 去掉纯空行
        rows.RemoveAll(r => r.Length == 0 || r.All(string.IsNullOrWhiteSpace));
        return rows;
    }

    // ---------------------------------------------------------------- JSON

    public static ImportResult FromJson(string text)
    {
        var result = new ImportResult();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            result.Issues.Add(new ImportIssue(0, true, $"JSON 解析失败：{ex.Message}"));
            return result;
        }

        using (doc)
        {
            var root = doc.RootElement;
            JsonElement array = root;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetProperty(root, out var cardsProp, "cards", "words", "items", "list", "词库", "词汇"))
                {
                    array = cardsProp;
                }
                else
                {
                    result.Issues.Add(new ImportIssue(0, true, "JSON 根对象里找不到 cards / words 数组。"));
                    return result;
                }
            }

            if (array.ValueKind != JsonValueKind.Array)
            {
                result.Issues.Add(new ImportIssue(0, true, "JSON 顶层必须是数组，或包含 cards 数组的对象。"));
                return result;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var item in array.EnumerateArray())
            {
                index++;
                if (result.Cards.Count >= MaxRows)
                {
                    result.Issues.Add(new ImportIssue(index, true, $"超过单次导入上限 {MaxRows} 条。"));
                    break;
                }

                if (item.ValueKind != JsonValueKind.Object)
                {
                    result.Issues.Add(new ImportIssue(index, true, "数组元素必须是对象。"));
                    continue;
                }

                result.TotalRows++;
                var card = BuildCard(
                    key => TryGetProperty(item, out var el, KeysFor(key)) && el.ValueKind == JsonValueKind.String
                        ? el.GetString()
                        : null,
                    result,
                    index,
                    seen);
                if (card is not null)
                {
                    result.Cards.Add(card);
                }
            }
        }

        return result;
    }

    private static string[] KeysFor(string key) => key switch
    {
        "word" => WordKeys,
        "phonetic" => PhoneticKeys,
        "meaning" => MeaningKeys,
        "example" => ExampleKeys,
        "example_zh" => ExampleZhKeys,
        "level" => LevelKeys,
        "tags" => TagKeys,
        _ => Array.Empty<string>(),
    };

    private static bool TryGetProperty(JsonElement obj, out JsonElement value, params string[] names)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(prop.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    // ---------------------------------------------------------------- 共用

    private static VocabCard? BuildCard(Func<string, string?> get, ImportResult result, int line, HashSet<string> seen)
    {
        var word = get("word")?.Trim() ?? string.Empty;
        var meaning = get("meaning")?.Trim() ?? string.Empty;

        if (word.Length == 0)
        {
            result.Issues.Add(new ImportIssue(line, true, "单词为空。"));
            return null;
        }

        if (word.Length > MaxWordLength)
        {
            result.Issues.Add(new ImportIssue(line, true, $"单词超过 {MaxWordLength} 个字符。"));
            return null;
        }

        if (meaning.Length == 0)
        {
            result.Issues.Add(new ImportIssue(line, true, $"「{word}」缺少释义。"));
            return null;
        }

        if (meaning.Length > MaxMeaningLength)
        {
            result.Issues.Add(new ImportIssue(line, false, $"「{word}」的释义超过 {MaxMeaningLength} 字符，已截断。"));
            meaning = meaning[..MaxMeaningLength];
        }

        var id = VocabCard.MakeId(word);
        if (!seen.Add(id))
        {
            result.Duplicates++;
            result.Issues.Add(new ImportIssue(line, false, $"「{word}」重复，保留第一次出现的记录。"));
            return null;
        }

        var tagsRaw = get("tags") ?? string.Empty;
        var tags = tagsRaw
            .Split(new[] { ';', '|', ',', '、', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        var level = get("level")?.Trim();
        return new VocabCard
        {
            Id = id,
            Word = word,
            Phonetic = Truncate(get("phonetic"), 80),
            Meaning = meaning,
            ExampleEn = Truncate(get("example"), 400),
            ExampleZh = Truncate(get("example_zh"), 400),
            Level = string.IsNullOrWhiteSpace(level) ? "CET6" : Truncate(level, 24),
            Tags = tags,
        };
    }

    private static string Truncate(string? value, int max)
    {
        var v = value?.Trim() ?? string.Empty;
        return v.Length <= max ? v : v[..max];
    }

}