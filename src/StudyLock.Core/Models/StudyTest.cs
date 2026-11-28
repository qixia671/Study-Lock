namespace StudyLock.Core.Models;

/// <summary>严格测试里的两种题型。</summary>
public enum TestQuestionKind
{
    /// <summary>给单词，选释义。</summary>
    Meaning = 0,

    /// <summary>给释义，拼出单词。</summary>
    Spelling = 1,
}

/// <summary>
/// 一道测试题。题目由服务端生成并保存进会话状态，客户端只负责显示与作答，
/// 正确答案永远不下发给界面。
/// </summary>
public sealed class TestQuestion
{
    public string Id { get; set; } = string.Empty;

    public string CardId { get; set; } = string.Empty;

    public TestQuestionKind Kind { get; set; }

    public string Prompt { get; set; } = string.Empty;

    /// <summary>选择题显示的单词音标（拼写题没有）。</summary>
    public string? Phonetic { get; set; }

    public List<string> Options { get; set; } = new();

    public int CorrectIndex { get; set; }

    /// <summary>标准答案（拼写题用来比对，选择题用来在答错时告诉用户）。</summary>
    public string Answer { get; set; } = string.Empty;

    public TestQuestion? Clone() => new()
    {
        Id = Id,
        CardId = CardId,
        Kind = Kind,
        Prompt = Prompt,
        Phonetic = Phonetic,
        Options = new List<string>(Options),
        CorrectIndex = CorrectIndex,
        Answer = Answer,
    };
}

/// <summary>一次测试的完整题目与通过线。</summary>
public sealed class TestPlan
{
    public List<TestQuestion> Questions { get; set; } = new();

    public int PassLine { get; set; }

    public int MaxWrong { get; set; }

    public int Total => Questions.Count;
}