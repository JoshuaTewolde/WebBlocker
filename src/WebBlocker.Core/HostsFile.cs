using System.Runtime.InteropServices;
using System.Text;

namespace WebBlocker.Core;

/// <summary>
/// Pure text logic for WebBlocker's managed section of the hosts file. Everything
/// outside the markers is left exactly as it was.
/// </summary>
public static class HostsSection
{
    public const string Begin = "# >>> WebBlocker (managed by WebBlocker - edits here are overwritten) >>>";
    public const string End = "# <<< WebBlocker <<<";

    public static string Replace(string original, IReadOnlyCollection<string> hostNames)
    {
        var nl = original.Contains("\r\n") ? "\r\n" : original.Contains('\n') ? "\n" : "\r\n";
        var lines = Split(original);

        var begin = lines.FindIndex(l => l.Trim() == Begin);
        if (begin >= 0)
        {
            var end = lines.FindIndex(begin, l => l.Trim() == End);
            if (end < 0)
                throw new InvalidDataException(
                    "The hosts file has a WebBlocker start marker but no end marker. Fix or remove the WebBlocker section by hand.");
            lines.RemoveRange(begin, end - begin + 1);
        }

        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);

        if (hostNames.Count > 0)
        {
            if (lines.Count > 0) lines.Add("");
            lines.Add(Begin);
            foreach (var h in hostNames)
            {
                lines.Add($"0.0.0.0 {h}");
                lines.Add($":: {h}");
            }
            lines.Add(End);
        }

        return lines.Count == 0 ? "" : string.Join(nl, lines) + nl;
    }

    /// <summary>Hostnames currently listed in the managed section.</summary>
    public static IReadOnlyList<string> ReadManaged(string content)
    {
        var lines = Split(content);
        var begin = lines.FindIndex(l => l.Trim() == Begin);
        if (begin < 0) return [];
        var end = lines.FindIndex(begin, l => l.Trim() == End);
        if (end < 0) end = lines.Count;

        return lines.Skip(begin + 1).Take(end - begin - 1)
            .Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length >= 2 && p[0] == "0.0.0.0")
            .Select(p => p[1])
            .ToList();
    }

    private static List<string> Split(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);   // trailing newline
        return lines;
    }
}

/// <summary>Reads and writes the real hosts file. Writing needs administrator rights.</summary>
public sealed partial class HostsFileManager(string? path = null)
{
    public string Path { get; } = path ?? System.IO.Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");

    public string BackupPath => Path + ".webblocker.bak";

    public IReadOnlyList<string> ReadBlocked() =>
        File.Exists(Path) ? HostsSection.ReadManaged(File.ReadAllText(Path)) : [];

    /// <summary>Writes the managed section. Returns false if nothing needed to change.</summary>
    public bool Apply(IReadOnlyCollection<string> hostNames)
    {
        var original = File.Exists(Path) ? File.ReadAllText(Path) : "";
        var updated = HostsSection.Replace(original, hostNames);
        if (updated == original) return false;

        if (!File.Exists(BackupPath) && File.Exists(Path))
            File.Copy(Path, BackupPath);

        WriteWithRetry(updated);
        FlushDnsCache();
        return true;
    }

    // Antivirus and the DNS client sometimes hold the hosts file open for a moment.
    private void WriteWithRetry(string content)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.WriteAllText(Path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(200 * attempt);
            }
        }
    }

    [LibraryImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DnsFlushResolverCache();

    /// <summary>Same as "ipconfig /flushdns": makes Windows forget old answers right away.</summary>
    public static void FlushDnsCache()
    {
        try { DnsFlushResolverCache(); } catch { /* best effort */ }
    }
}
