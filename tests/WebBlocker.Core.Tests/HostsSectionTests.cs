using WebBlocker.Core;

namespace WebBlocker.Core.Tests;

public class HostsSectionTests
{
    private const string Stock =
        "# Copyright (c) 1993-2009 Microsoft Corp.\r\n#\r\n# localhost name resolution is handled within DNS itself.\r\n#\t127.0.0.1       localhost\r\n";

    [Fact]
    public void AddsSectionAndKeepsEverythingElse()
    {
        var result = HostsSection.Replace(Stock, ["reddit.com", "www.reddit.com"]);

        Assert.StartsWith(Stock, result);
        Assert.Contains("0.0.0.0 reddit.com\r\n:: reddit.com\r\n", result);
        Assert.Contains("0.0.0.0 www.reddit.com\r\n", result);
        Assert.EndsWith(HostsSection.End + "\r\n", result);
        Assert.DoesNotContain("\n\n\n", result.Replace("\r\n", "\n"));
    }

    [Fact]
    public void ReplacesExistingSectionInsteadOfAddingAnother()
    {
        var once = HostsSection.Replace(Stock, ["a.com"]);
        var twice = HostsSection.Replace(once, ["b.com"]);

        Assert.Single(AllIndexes(twice, HostsSection.Begin));
        Assert.DoesNotContain("a.com", twice);
        Assert.Contains("0.0.0.0 b.com", twice);
    }

    [Fact]
    public void KeepsUserLinesAfterTheSection()
    {
        var withSection = HostsSection.Replace(Stock, ["a.com"]) + "10.0.0.5 myserver\r\n";
        var result = HostsSection.Replace(withSection, ["b.com"]);
        Assert.Contains("10.0.0.5 myserver", result);
    }

    [Fact]
    public void EmptyListRemovesSectionAndRestoresOriginal()
    {
        var blocked = HostsSection.Replace(Stock, ["a.com"]);
        Assert.Equal(Stock, HostsSection.Replace(blocked, []));
    }

    [Fact]
    public void IsIdempotent()
    {
        var once = HostsSection.Replace(Stock, ["a.com", "b.com"]);
        Assert.Equal(once, HostsSection.Replace(once, ["a.com", "b.com"]));
    }

    [Fact]
    public void KeepsUnixLineEndings()
    {
        var unix = Stock.Replace("\r\n", "\n");
        var result = HostsSection.Replace(unix, ["a.com"]);
        Assert.DoesNotContain("\r", result);
    }

    [Fact]
    public void WorksOnEmptyFile()
    {
        Assert.Equal("", HostsSection.Replace("", []));
        var result = HostsSection.Replace("", ["a.com"]);
        Assert.StartsWith(HostsSection.Begin, result);
    }

    [Fact]
    public void RefusesBrokenSection()
    {
        var broken = Stock + HostsSection.Begin + "\r\n0.0.0.0 a.com\r\n";
        Assert.Throws<InvalidDataException>(() => HostsSection.Replace(broken, ["b.com"]));
    }

    [Fact]
    public void ReadsManagedHostNames()
    {
        var content = "0.0.0.0 outside.com\r\n" + HostsSection.Replace(Stock, ["a.com", "www.a.com"]);
        Assert.Equal(["a.com", "www.a.com"], HostsSection.ReadManaged(content));
        Assert.Empty(HostsSection.ReadManaged(Stock));
    }

    private static List<int> AllIndexes(string s, string value)
    {
        var list = new List<int>();
        for (var i = s.IndexOf(value); i >= 0; i = s.IndexOf(value, i + 1)) list.Add(i);
        return list;
    }
}
