namespace Keydral.Core.Tests;

public class SecretNameTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("7")]
    [InlineData("db-password")]
    [InlineData("Team_A.api-key.2")]
    [InlineData("search-key")]
    [InlineData("a..b")]
    public void GetError_AcceptsNamesThatAreTheSameInAUrl(string name)
    {
        Assert.Null(SecretName.GetError(name));
        Assert.Equal(name, Uri.EscapeDataString(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("-a")]
    [InlineData("_a")]
    [InlineData("a b")]
    [InlineData("a\n")]
    [InlineData("a/b")]
    [InlineData("a%2Fb")]
    [InlineData("a?b")]
    [InlineData("a#b")]
    [InlineData("a*")]
    [InlineData("å")]
    [InlineData("a\x0301")]
    [InlineData("search")]
    [InlineData("SEARCH")]
    public void GetError_RejectsOtherNames(string? name)
    {
        Assert.NotNull(SecretName.GetError(name));
    }

    [Fact]
    public void GetError_ChecksTheLength()
    {
        Assert.Null(SecretName.GetError(new string('a', 256)));
        Assert.NotNull(SecretName.GetError(new string('a', 257)));
    }
}
