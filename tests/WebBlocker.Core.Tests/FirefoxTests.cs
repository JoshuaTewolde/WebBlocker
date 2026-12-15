using WebBlocker.Core;

namespace WebBlocker.Core.Tests;

public class UserJsTests
{
    [Fact]
    public void AddsSettingToEmptyFile()
    {
        var result = UserJs.Apply("");
        Assert.Contains("user_pref(\"network.trr.mode\", 5);", result);
        Assert.True(UserJs.IsApplied(result));
    }

    [Fact]
    public void KeepsExistingPrefsAndIsIdempotent()
    {
        var existing = "user_pref(\"browser.startup.page\", 3);\n";
        var once = UserJs.Apply(existing);
        Assert.StartsWith(existing, once);
        Assert.Equal(once, UserJs.Apply(once));
    }

    [Fact]
    public void RemoveRestoresOriginal()
    {
        var existing = "user_pref(\"browser.startup.page\", 3);\n";
        Assert.Equal(existing, UserJs.Remove(UserJs.Apply(existing)));
        Assert.Equal("", UserJs.Remove(UserJs.Apply("")));
    }
}

public class FirefoxProfilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wb-ff-" + Guid.NewGuid().ToString("N"));

    public FirefoxProfilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void FindsRelativeAndAbsoluteProfilesThatExist()
    {
        var absolute = Path.Combine(_dir, "elsewhere", "custom");
        Directory.CreateDirectory(Path.Combine(_dir, "Profiles", "abc.default-release"));
        Directory.CreateDirectory(absolute);
        File.WriteAllText(Path.Combine(_dir, "profiles.ini"), $"""
            [Install308046B0AF4A39CB]
            Default=Profiles/abc.default-release
            Locked=1

            [Profile1]
            Name=missing
            IsRelative=1
            Path=Profiles/gone.default

            [Profile0]
            Name=default-release
            IsRelative=1
            Path=Profiles/abc.default-release

            [Profile2]
            Name=custom
            IsRelative=0
            Path={absolute}

            [General]
            StartWithLastProfile=1
            """);

        var found = FirefoxProfiles.Find(_dir);

        Assert.Equal(2, found.Count);
        Assert.Contains(Path.Combine(_dir, "Profiles", "abc.default-release"), found);
        Assert.Contains(absolute, found);
    }

    [Fact]
    public void ManagerWritesAndRestoresUserJs()
    {
        var appData = _dir;
        var ffDir = FirefoxProfiles.FirefoxDir(appData);
        var profile = Path.Combine(ffDir, "Profiles", "p1");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(ffDir, "profiles.ini"), "[Profile0]\nIsRelative=1\nPath=Profiles/p1\n");

        var mgr = new FirefoxDohManager(appData);
        Assert.Single(mgr.ProfilesMissingFix());

        Assert.Single(mgr.TurnOffDoh());
        Assert.Empty(mgr.ProfilesMissingFix());
        Assert.Empty(mgr.TurnOffDoh());                      // already done

        Assert.Single(mgr.Restore());
        Assert.False(File.Exists(Path.Combine(profile, "user.js")));   // we created it, so we remove it
    }
}
