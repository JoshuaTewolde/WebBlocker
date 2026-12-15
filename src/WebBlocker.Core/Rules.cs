using System.Text.Json;
using System.Text.Json.Serialization;

namespace WebBlocker.Core;

public sealed class BlockRule
{
    /// <summary>Subdomains blocked alongside the domain unless the user says otherwise.</summary>
    public static readonly string[] DefaultSubdomains = ["www", "m"];

    public string Domain { get; set; } = "";

    /// <summary>
    /// The hosts file has no wildcards: blocking reddit.com does not block old.reddit.com.
    /// Each subdomain to block in the hosts file has to be listed here. (The URL watcher
    /// matches every subdomain on its own.)
    /// </summary>
    public List<string> Subdomains { get; set; } = [.. DefaultSubdomains];

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Null: always blocked. A number: allowed for this many minutes a day, then blocked
    /// until the day ends (6 AM).
    /// </summary>
    public int? DailyLimitMinutes { get; set; }

    /// <summary>When this rule last changed (to the millisecond), for syncing with the phone.</summary>
    public DateTime? UpdatedUtc { get; set; }

    [JsonIgnore] public bool IsAlwaysBlocked => Enabled && DailyLimitMinutes is null;
    [JsonIgnore] public bool IsLimited => Enabled && DailyLimitMinutes is not null;

    /// <summary>Every hostname this rule puts in the hosts file.</summary>
    public IEnumerable<string> HostNames()
    {
        yield return Domain;
        foreach (var sub in Subdomains.Distinct())
            yield return $"{sub}.{Domain}";
    }

    /// <summary>True for the domain itself and any subdomain of it.</summary>
    public bool Matches(string host) => DomainName.IsSameOrSubdomain(host, Domain);
}

/// <summary>How annoying it is to get around a block. Edit rules.json (as administrator) to change.</summary>
public sealed class UnlockSettings
{
    /// <summary>Characters to type for the first unlock or loosening of the day.</summary>
    public int ChallengeLength { get; set; } = 40;

    /// <summary>Extra characters for each further unlock or loosening that day.</summary>
    public int ChallengeStep { get; set; } = 20;

    public int MaxChallengeLength { get; set; } = 200;

    /// <summary>Minutes between typing the text and the change happening.</summary>
    public int DelayMinutes { get; set; } = 5;

    /// <summary>Longest temporary unlock allowed.</summary>
    public int MaxUnlockMinutes { get; set; } = 60;
}

public sealed class RuleSet
{
    public int Version { get; set; } = 1;
    public List<BlockRule> Sites { get; set; } = [];
    public UnlockSettings Unlock { get; set; } = new();

    /// <summary>Sites removed recently, so a synced device removes them too instead of adding them back.</summary>
    public List<RemovedSite> Removed { get; set; } = [];

    public BlockRule? Find(string domain) =>
        Sites.FirstOrDefault(r => string.Equals(r.Domain, domain, StringComparison.OrdinalIgnoreCase));

    /// <summary>The enabled rule that covers this host, most specific domain first.</summary>
    public BlockRule? Match(string host) =>
        Sites.Where(r => r.Enabled && r.Matches(host)).OrderByDescending(r => r.Domain.Length).FirstOrDefault();

    /// <summary>
    /// All hostnames that should be in the hosts file right now: always-blocked rules, plus
    /// limited rules whose daily time is used up, minus sites temporarily unlocked.
    /// Sorted and de-duplicated.
    /// </summary>
    public IReadOnlyList<string> BlockedHostNames(IEnumerable<string>? limitReached = null, IEnumerable<string>? unlocked = null)
    {
        var reached = new HashSet<string>(limitReached ?? [], StringComparer.OrdinalIgnoreCase);
        var open = new HashSet<string>(unlocked ?? [], StringComparer.OrdinalIgnoreCase);
        return Sites.Where(r => !open.Contains(r.Domain))
                    .Where(r => r.IsAlwaysBlocked || (r.IsLimited && reached.Contains(r.Domain)))
                    .SelectMany(r => r.HostNames())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.Ordinal)
                    .ToList();
    }
}

/// <summary>A site that was removed, and when.</summary>
public sealed record RemovedSite(string Domain, DateTime RemovedUtc);

public static class JsonFiles
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Same naming, but on one line (for pipe messages).</summary>
    public static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };

    public static T Load<T>(string path) where T : new() =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T() : new T();

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, overwrite: true);
    }
}

public static class AppPaths
{
    /// <summary>C:\ProgramData\WebBlocker: rules and limit state, written by the service.</summary>
    public static string SharedDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WebBlocker");

    /// <summary>%LOCALAPPDATA%\WebBlocker: the signed-in user's browsing history.</summary>
    public static string UserDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WebBlocker");
}

/// <summary>Reads and writes rules.json (by default in C:\ProgramData\WebBlocker).</summary>
public sealed class RulesStore(string path)
{
    public static string DefaultPath => System.IO.Path.Combine(AppPaths.SharedDir, "rules.json");

    public string Path { get; } = path;

    public RuleSet Load() => JsonFiles.Load<RuleSet>(Path);

    public void Save(RuleSet rules) => JsonFiles.Save(Path, rules);
}
