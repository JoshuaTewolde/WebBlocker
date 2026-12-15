using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WebBlocker.Core;

// Syncing rules between devices through ntfy.sh (a free, open-source message relay).
//
// Both devices know the same pairing code. From it they derive an AES key and a secret
// topic name. Each device posts its whole site list, encrypted, to the topic when it
// changes (and every few hours), and reads the other's posts every couple of minutes.
// For each site, the newest change wins. ntfy.sh only ever sees encrypted data.

/// <summary>Pairing codes: 16 characters, shown as XXXX-XXXX-XXXX-XXXX (80 bits).</summary>
public static class SyncCode
{
    public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";   // no I, O, 0, 1
    public const int Length = 16;

    public static string New() => Format(RandomNumberGenerator.GetString(Alphabet, Length));

    /// <summary>Upper case, no spaces or dashes; null if it isn't a valid code.</summary>
    public static string? Normalize(string? input)
    {
        if (input is null) return null;
        var s = string.Concat(input.Where(c => !char.IsWhiteSpace(c) && c != '-')).ToUpperInvariant();
        return s.Length == Length && s.All(Alphabet.Contains) ? s : null;
    }

    public static string Format(string code)
    {
        var s = Normalize(code) ?? throw new ArgumentException("Not a pairing code.");
        return string.Join('-', s.Chunk(4).Select(c => new string(c)));
    }
}

/// <summary>The key and topic that come from a pairing code, and sealing/opening messages.</summary>
public sealed class SyncKey
{
    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("WebBlocker sync v1");
    private static readonly byte[] Aad = Encoding.UTF8.GetBytes("WebBlocker sync v1");
    public const int Iterations = 200_000;

    public byte[] Key { get; }
    public string Topic { get; }

    private SyncKey(byte[] key, string topic) { Key = key; Topic = topic; }

    public static SyncKey FromCode(string code)
    {
        var normalized = SyncCode.Normalize(code) ?? throw new ArgumentException("Not a pairing code.");
        var bytes = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(normalized), Salt, Iterations, HashAlgorithmName.SHA256, 48);
        return new SyncKey(bytes[..32], "wb" + Convert.ToHexString(bytes, 32, 16).ToLowerInvariant());
    }

    /// <summary>gzip, then AES-256-GCM; base64 of nonce + ciphertext + tag.</summary>
    public string Seal(string text) => Seal(text, RandomNumberGenerator.GetBytes(12));

    internal string Seal(string text, byte[] nonce)
    {
        byte[] plain;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
                gz.Write(Encoding.UTF8.GetBytes(text));
            plain = ms.ToArray();
        }
        var output = new byte[12 + plain.Length + 16];
        nonce.CopyTo(output, 0);
        using var aes = new AesGcm(Key, 16);
        aes.Encrypt(nonce, plain, output.AsSpan(12, plain.Length), output.AsSpan(12 + plain.Length, 16), Aad);
        return Convert.ToBase64String(output);
    }

    /// <summary>The text, or null if it wasn't sealed with this key (or is damaged).</summary>
    public string? Open(string sealedText)
    {
        try
        {
            var data = Convert.FromBase64String(sealedText.Trim());
            if (data.Length < 12 + 16) return null;
            var plain = new byte[data.Length - 28];
            using var aes = new AesGcm(Key, 16);
            aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(12, plain.Length), data.AsSpan(data.Length - 16), plain, Aad);
            using var gz = new GZipStream(new MemoryStream(plain), CompressionMode.Decompress);
            using var reader = new StreamReader(gz, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is FormatException or CryptographicException or InvalidDataException)
        {
            return null;
        }
    }
}

/// <summary>What a device posts: its whole site list.</summary>
public sealed record SyncMessage(
    int V, string Device, string Name, DateTime SentUtc, List<BlockRule> Sites, List<RemovedSite> Removed);

/// <summary>Merging two devices' site lists. The same rules are in the phone app (SyncMerge.kt).</summary>
public static class SyncMerge
{
    /// <summary>Removed-site markers are kept this long, then forgotten.</summary>
    public static readonly TimeSpan KeepRemoved = TimeSpan.FromDays(60);

    /// <summary>To the millisecond (what the phone keeps), so both sides compare equal.</summary>
    public static DateTime Truncate(DateTime t) =>
        new(t.Ticks - t.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    /// <summary>
    /// For each site, the newest of: this device's rule, the other's rule, and either
    /// device's "removed" marker. A rule beats a removal made at the same moment. Rules
    /// with no time (from before sync) count as oldest. Unlock settings stay this device's.
    /// </summary>
    public static RuleSet Merge(RuleSet local, List<BlockRule> remoteSites, List<RemovedSite> remoteRemoved, DateTime now)
    {
        static string Key(string d) => d.ToLowerInvariant();
        var localSites = local.Sites.ToDictionary(s => Key(s.Domain));
        var otherSites = remoteSites.GroupBy(s => Key(s.Domain)).ToDictionary(g => g.Key, g => g.First());
        var removedAt = new Dictionary<string, DateTime>();
        foreach (var r in local.Removed.Concat(remoteRemoved))
        {
            var k = Key(r.Domain);
            var t = Truncate(r.RemovedUtc);
            if (!removedAt.TryGetValue(k, out var prev) || t > prev) removedAt[k] = t;
        }

        var result = new RuleSet { Version = local.Version, Unlock = local.Unlock };
        foreach (var domain in localSites.Keys.Concat(otherSites.Keys).Concat(removedAt.Keys).Distinct().Order(StringComparer.Ordinal))
        {
            localSites.TryGetValue(domain, out var a);
            otherSites.TryGetValue(domain, out var b);
            var site = Newer(a, b);
            var siteTime = site?.UpdatedUtc is { } u ? Truncate(u) : DateTime.MinValue;
            if (site is not null && (!removedAt.TryGetValue(domain, out var removed) || siteTime >= removed))
                result.Sites.Add(Copy(site));
            else if (removedAt.TryGetValue(domain, out var when) && now - when < KeepRemoved)
                result.Removed.Add(new RemovedSite(domain, when));
        }
        return result;
    }

    private static BlockRule? Newer(BlockRule? a, BlockRule? b)
    {
        if (a is null || b is null) return a ?? b;
        var ta = a.UpdatedUtc is { } x ? Truncate(x) : DateTime.MinValue;
        var tb = b.UpdatedUtc is { } y ? Truncate(y) : DateTime.MinValue;
        if (ta != tb) return ta > tb ? a : b;
        // Same moment: pick the same one on both devices.
        return string.CompareOrdinal(Canonical(a), Canonical(b)) >= 0 ? a : b;
    }

    /// <summary>A site's settings as text (identical in the phone app).</summary>
    public static string Canonical(BlockRule r) =>
        $"{r.Domain.ToLowerInvariant()}|{(r.Enabled ? "true" : "false")}|{r.DailyLimitMinutes?.ToString() ?? ""}|{string.Join(",", r.Subdomains)}";

    /// <summary>A fingerprint of the site list, to tell whether two devices agree.</summary>
    public static string Digest(RuleSet set) => Digest(set.Sites, set.Removed);

    public static string Digest(IEnumerable<BlockRule> sites, IEnumerable<RemovedSite> removed)
    {
        var lines = sites.Select(s => Canonical(s) + "|" + Millis(s.UpdatedUtc))
            .Concat(removed.Select(r => "-" + r.Domain.ToLowerInvariant() + "|" + Millis(r.RemovedUtc)))
            .Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))))[..16];
    }

    private static long Millis(DateTime? t) =>
        t is { } v ? (long)(Truncate(v) - DateTime.UnixEpoch).TotalMilliseconds : 0;

    /// <summary>"added x.com, removed y.com" for the event log.</summary>
    public static string Describe(RuleSet before, RuleSet after)
    {
        var parts = new List<string>();
        foreach (var s in after.Sites)
        {
            var old = before.Find(s.Domain);
            if (old is null) parts.Add($"added {s.Domain}");
            else if (Canonical(old) != Canonical(s)) parts.Add($"changed {s.Domain}");
        }
        parts.AddRange(before.Sites.Where(s => after.Find(s.Domain) is null).Select(s => $"removed {s.Domain}"));
        return parts.Count == 0 ? "no visible changes" : string.Join(", ", parts);
    }

    private static BlockRule Copy(BlockRule r) => new()
    {
        Domain = r.Domain.ToLowerInvariant(),
        Subdomains = [.. r.Subdomains],
        Enabled = r.Enabled,
        DailyLimitMinutes = r.DailyLimitMinutes,
        UpdatedUtc = r.UpdatedUtc is { } u ? Truncate(u) : null,
    };
}

public sealed class SyncPeer
{
    public string Name { get; set; } = "";
    public DateTime LastSeenUtc { get; set; }
}

/// <summary>sync.json: the pairing code and how syncing is going.</summary>
public sealed class SyncSettings
{
    public string? Code { get; set; }
    public string DeviceId { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
    public string? LastDigestSent { get; set; }
    public DateTime? LastSentUtc { get; set; }
    public long LastMessageTime { get; set; }   // ntfy's unix time of the newest message read
    public DateTime? LastCheckUtc { get; set; }
    public DateTime? LastReceivedUtc { get; set; }
    public string? LastError { get; set; }
    public Dictionary<string, SyncPeer> Peers { get; set; } = [];

    public static string DefaultPath => Path.Combine(AppPaths.SharedDir, "sync.json");
}

/// <summary>Sync status for the CLI.</summary>
public sealed record SyncInfo(
    bool Paired, string? Code, DateTime? LastSentUtc, DateTime? LastCheckUtc, DateTime? LastReceivedUtc,
    string? LastError, List<string> Peers);

/// <summary>Runs sync for the PC: talks to ntfy.sh and merges through <see cref="ServiceCore"/>.</summary>
public sealed class SyncManager(ServiceCore core, string settingsPath, HttpClient http, string server = "https://ntfy.sh")
{
    public static readonly TimeSpan Heartbeat = TimeSpan.FromHours(4);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _settingsLock = new();
    private SyncKey? _key;
    private string? _keyCode;

    public string DeviceName { get; init; } = "PC (" + Environment.MachineName + ")";

    private SyncSettings Load() { lock (_settingsLock) return JsonFiles.Load<SyncSettings>(settingsPath); }
    private void Save(SyncSettings s) { lock (_settingsLock) JsonFiles.Save(settingsPath, s); }

    private SyncKey KeyFor(string code)
    {
        if (_keyCode != code) { _key = SyncKey.FromCode(code); _keyCode = code; }
        return _key!;
    }

    public bool IsPaired => Load().Code is not null;

    /// <summary>The pipe commands that start with "sync-".</summary>
    public PipeResponse Handle(PipeRequest r)
    {
        var s = Load();
        switch (r.Command)
        {
            case Commands.SyncNew:
                s = new SyncSettings { DeviceId = s.DeviceId, Code = SyncCode.New() };
                Save(s);
                return Info(s, "New pairing code made. Type it into the phone app (Sync with PC › Pair).");
            case Commands.SyncJoin:
                var code = SyncCode.Normalize(r.Answer);
                if (code is null) return PipeResponse.Error("That isn't a pairing code (16 letters and digits, like ABCD-EFGH-JKLM-NPQR).");
                s = new SyncSettings { DeviceId = s.DeviceId, Code = SyncCode.Format(code) };
                Save(s);
                return Info(s, "Paired. Syncing shortly.");
            case Commands.SyncOff:
                Save(new SyncSettings { DeviceId = s.DeviceId });
                return Info(Load(), "Sync is off on this PC. (The rules here are kept.)");
            default:
                return Info(s, s.Code is null ? "Sync is off." : "Sync is on.");
        }
    }

    public PipeResponse Status(string message) => Info(Load(), message);

    /// <summary>Asks the background loop to sync now (after a rule change).</summary>
    public void Poke()
    {
        if (Wake.CurrentCount == 0) Wake.Release();
    }

    public SemaphoreSlim Wake { get; } = new(0, 1);

    private static PipeResponse Info(SyncSettings s, string message) => new(true, message,
        Sync: new SyncInfo(s.Code is not null, s.Code, s.LastSentUtc, s.LastCheckUtc, s.LastReceivedUtc, s.LastError,
            s.Peers.Values.OrderByDescending(p => p.LastSeenUtc).Select(p => $"{p.Name}, last heard {p.LastSeenUtc:u}").ToList()));

    /// <summary>Reads the other devices' posts, merges them, and posts this PC's rules if needed.</summary>
    public async Task RunOnceAsync(CancellationToken stop)
    {
        if (!await _gate.WaitAsync(0, stop)) return;
        try
        {
            var s = Load();
            if (s.Code is null) return;
            var key = KeyFor(s.Code);
            var now = DateTime.UtcNow;
            var peerNeedsUs = false;

            try
            {
                var since = s.LastMessageTime > 0 ? s.LastMessageTime.ToString() : "12h";
                var body = await http.GetStringAsync($"{server}/{key.Topic}/json?poll=1&since={since}", stop);
                foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    using var doc = JsonDocument.Parse(line);
                    var e = doc.RootElement;
                    if (e.GetProperty("event").GetString() != "message") continue;
                    var time = e.TryGetProperty("time", out var t) ? t.GetInt64() : 0;
                    var text = e.TryGetProperty("message", out var m) ? m.GetString() : null;
                    if (e.TryGetProperty("attachment", out var att) && att.TryGetProperty("url", out var url))
                        text = await http.GetStringAsync(url.GetString(), stop);   // long posts become attachments
                    s.LastMessageTime = Math.Max(s.LastMessageTime, time);
                    if (text is null || key.Open(text) is not { } json) continue;

                    var msg = JsonSerializer.Deserialize<SyncMessage>(json, JsonFiles.Compact);
                    if (msg is null || msg.Device == s.DeviceId) continue;
                    s.Peers[msg.Device] = new SyncPeer { Name = msg.Name, LastSeenUtc = now };
                    s.LastReceivedUtc = now;
                    core.MergeRemote(msg.Sites ?? [], msg.Removed ?? [], msg.Name);
                    // The other device is missing something we have: post ours (once per their post).
                    if (SyncMerge.Digest(core.CurrentRules()) != SyncMerge.Digest(msg.Sites ?? [], msg.Removed ?? [])
                        && (s.LastSentUtc is null || msg.SentUtc > s.LastSentUtc))
                        peerNeedsUs = true;
                }
                s.LastCheckUtc = now;

                var rules = core.CurrentRules();
                var digest = SyncMerge.Digest(rules);
                if (peerNeedsUs || digest != s.LastDigestSent || s.LastSentUtc is null || now - s.LastSentUtc > Heartbeat)
                {
                    var msg = new SyncMessage(1, s.DeviceId, DeviceName, SyncMerge.Truncate(now), rules.Sites, rules.Removed);
                    var sealedText = key.Seal(JsonSerializer.Serialize(msg, JsonFiles.Compact));
                    using var content = new StringContent(sealedText, Encoding.UTF8);
                    content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                    using var response = await http.PostAsync($"{server}/{key.Topic}", content, stop);
                    response.EnsureSuccessStatusCode();
                    s.LastSentUtc = now;
                    s.LastDigestSent = digest;
                }
                s.LastError = null;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                if (stop.IsCancellationRequested) throw;
                s.LastError = $"{now:u}: {e.Message}";
            }

            // Keep pairing changes made meanwhile (sync new/join/off) instead of overwriting them.
            var latest = Load();
            if (latest.Code == s.Code) Save(s);
        }
        finally
        {
            _gate.Release();
        }
    }
}
