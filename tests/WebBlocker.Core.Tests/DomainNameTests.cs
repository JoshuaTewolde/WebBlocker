using WebBlocker.Core;

namespace WebBlocker.Core.Tests;

public class DomainNameTests
{
    [Theory]
    [InlineData("reddit.com", "reddit.com")]
    [InlineData("  Reddit.COM ", "reddit.com")]
    [InlineData("www.reddit.com", "reddit.com")]
    [InlineData("https://www.reddit.com/r/all?x=1", "reddit.com")]
    [InlineData("http://old.reddit.com:8080/", "old.reddit.com")]
    [InlineData("*.youtube.com", "youtube.com")]
    [InlineData("news.ycombinator.com.", "news.ycombinator.com")]
    [InlineData("bücher.de", "xn--bcher-kva.de")]
    public void Normalizes(string input, string expected) =>
        Assert.Equal(expected, DomainName.Normalize(input));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("localhost")]
    [InlineData("192.168.1.1")]
    [InlineData("-bad-.com")]
    [InlineData("not a site")]
    public void RejectsNonDomains(string input) =>
        Assert.Throws<ArgumentException>(() => DomainName.Normalize(input));

    [Theory]
    [InlineData("old", "old")]
    [InlineData("A.B", "a.b")]
    public void NormalizesSubdomains(string input, string expected) =>
        Assert.Equal(expected, DomainName.NormalizeSubdomain(input));

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("-x")]
    public void RejectsBadSubdomains(string input) =>
        Assert.Throws<ArgumentException>(() => DomainName.NormalizeSubdomain(input));
}
