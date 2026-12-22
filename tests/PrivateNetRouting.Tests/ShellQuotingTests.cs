using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Tests;

public class ShellQuotingTests
{
    [Fact]
    public void PowerShellSingleQuoteDoublesQuotes()
    {
        Assert.Equal("'it''s'", ShellQuoting.PowerShellSingleQuote("it's"));
    }

    [Fact]
    public void BashSingleQuoteKeepsQuotesAndEscapesLineBreaks()
    {
        Assert.Equal("'it'\\''s'", ShellQuoting.BashSingleQuote("it's"));
        var quoted = ShellQuoting.BashSingleQuote("a\nb\rc");
        Assert.DoesNotContain('\n', quoted);
        Assert.DoesNotContain('\r', quoted);
        Assert.Equal("'a'$'\\n''b'$'\\r''c'", quoted);
    }

    [Fact]
    public void BashDoubleQuoteEscapesMetacharactersAndLineBreaks()
    {
        var escaped = ShellQuoting.BashDoubleQuote("a\"b$c`d\\e\nf\rg");
        Assert.DoesNotContain('\n', escaped);
        Assert.DoesNotContain('\r', escaped);
        Assert.Equal("a\\\"b\\$c\\`d\\\\e\"$'\\n'\"f\"$'\\r'\"g", escaped);
    }
}
