namespace WebBlocker.Core;

/// <summary>
/// Firefox's own DNS-over-HTTPS skips the Windows hosts file, so WebBlocker turns it
/// off with a few lines in each profile's user.js. (Use Windows' encrypted DNS instead.)
/// Firefox reads user.js at startup, so it applies after Firefox restarts.
/// </summary>
public static class UserJs
{
    public const string Begin = "// >>> WebBlocker >>>";
    public const string End = "// <<< WebBlocker <<<";

    private static readonly string[] Body =
    [
        "// Firefox's DNS-over-HTTPS bypasses the Windows hosts file, which WebBlocker uses to block sites.",
        "// Turn on encrypted DNS in Windows instead (Settings > Network & internet > DNS over HTTPS).",
        "user_pref(\"network.trr.mode\", 5);",
    ];

    public static string Apply(string existing) => Rewrite(existing, include: true);

    public static string Remove(string existing) => Rewrite(existing, include: false);

    public static bool IsApplied(string existing) => existing.Contains(Begin) && existing.Contains(End);

    private static string Rewrite(string existing, bool include)
    {
        var nl = existing.Contains("\r\n") ? "\r\n" : existing.Contains('\n') ? "\n" : "\r\n";
        var lines = existing.Replace("\r\n", "\n").Split('\n').ToList();

        var b = lines.FindIndex(l => l.Trim() == Begin);
        if (b >= 0)
        {
            var e = lines.FindIndex(b, l => l.Trim() == End);
            lines.RemoveRange(b, (e < 0 ? lines.Count - 1 : e) - b + 1);
        }

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);

        if (include)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add(Begin);
            lines.AddRange(Body);
            lines.Add(End);
        }

        return lines.Count == 0 ? "" : string.Join(nl, lines) + nl;
    }
}

public static class FirefoxProfiles
{
    /// <summary>%APPDATA%\Mozilla\Firefox for the given Roaming AppData folder.</summary>
    public static string FirefoxDir(string appData) => Path.Combine(appData, "Mozilla", "Firefox");

    /// <summary>Profile folders listed in profiles.ini that exist on disk.</summary>
    public static IReadOnlyList<string> Find(string firefoxDir)
    {
        var ini = Path.Combine(firefoxDir, "profiles.ini");
        if (!File.Exists(ini)) return [];

        var result = new List<string>();
        string? path = null;
        var isRelative = true;

        void Flush()
        {
            if (path is null) return;
            var full = isRelative
                ? Path.GetFullPath(Path.Combine(firefoxDir, path.Replace('/', Path.DirectorySeparatorChar)))
                : path;
            if (Directory.Exists(full) && !result.Contains(full, StringComparer.OrdinalIgnoreCase))
                result.Add(full);
            path = null;
            isRelative = true;
        }

        var inProfile = false;
        foreach (var raw in File.ReadAllLines(ini))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                Flush();
                inProfile = line.StartsWith("[Profile", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inProfile) continue;
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (key.Equals("Path", StringComparison.OrdinalIgnoreCase)) path = value;
            else if (key.Equals("IsRelative", StringComparison.OrdinalIgnoreCase)) isRelative = value != "0";
        }
        Flush();
        return result;
    }
}

public sealed class FirefoxDohManager(string appData)
{
    public IReadOnlyList<string> Profiles() => FirefoxProfiles.Find(FirefoxProfiles.FirefoxDir(appData));

    /// <summary>Profiles whose user.js does not yet turn Firefox's DNS-over-HTTPS off.</summary>
    public IReadOnlyList<string> ProfilesMissingFix() =>
        Profiles().Where(p => !UserJs.IsApplied(ReadUserJs(p))).ToList();

    /// <summary>Adds the setting to every profile. Returns the profiles that changed.</summary>
    public IReadOnlyList<string> TurnOffDoh() => Rewrite(UserJs.Apply);

    /// <summary>Takes WebBlocker's lines back out of every profile.</summary>
    public IReadOnlyList<string> Restore() => Rewrite(UserJs.Remove);

    private IReadOnlyList<string> Rewrite(Func<string, string> change)
    {
        var changed = new List<string>();
        foreach (var profile in Profiles())
        {
            var file = Path.Combine(profile, "user.js");
            var before = ReadUserJs(profile);
            var after = change(before);
            if (after == before) continue;
            if (after.Length == 0) File.Delete(file);
            else File.WriteAllText(file, after);
            changed.Add(profile);
        }
        return changed;
    }

    private static string ReadUserJs(string profile)
    {
        var file = Path.Combine(profile, "user.js");
        return File.Exists(file) ? File.ReadAllText(file) : "";
    }
}
