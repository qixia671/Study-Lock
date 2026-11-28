using StudyLock.Core.Security;

namespace StudyLock.Tests;

/// <summary>链接容错：用户经常直接把 studylock:// 整段粘进输入框。</summary>
public class ProtocolLinkTests
{
    [Fact]
    public void ExtractsInviteCodeFromFullLink()
    {
        const string code = "SLI1.eyJpbnZpdGVJZCI6IkFCQyJ9";
        var link = "studylock://invite?code=" + code;

        Assert.Equal(code, ProtocolLink.Normalize(link));
        Assert.Equal("invite", ProtocolLink.ActionOf(link));
        Assert.True(ProtocolLink.IsLink(link));
    }

    [Fact]
    public void ExtractsTaskCodeFromUrlEncodedLink()
    {
        const string code = "SLT1.abc.DEF";
        var link = "studylock://task?code=" + Uri.EscapeDataString(code) + "&foo=1";

        Assert.Equal("task", ProtocolLink.ActionOf(link));
        Assert.Equal(code, ProtocolLink.Normalize(link));
    }

    [Fact]
    public void NormalizesPlainCodeAndWhitespace()
    {
        Assert.Equal("SLC1.abc.def", ProtocolLink.Normalize("  SLC1.abc.def\n"));
        Assert.False(ProtocolLink.IsLink("SLC1.abc.def"));
        Assert.Null(ProtocolLink.ActionOf("SLC1.abc.def"));
    }

    [Fact]
    public void EmptyInputIsEmpty()
    {
        Assert.Equal(string.Empty, ProtocolLink.Normalize(null));
        Assert.Equal(string.Empty, ProtocolLink.Normalize("   "));
    }
}