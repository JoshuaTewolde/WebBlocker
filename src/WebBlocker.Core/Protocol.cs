using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace WebBlocker.Core;

/// <summary>
/// Messages between the CLI / tray agent and the WebBlocker service: one JSON line each way
/// over the named pipe \\.\pipe\WebBlocker.
/// </summary>
public static class Commands
{
    public const string Status = "status";
    public const string Add = "add";
    public const string Remove = "remove";
    public const string SetEnabled = "set-enabled";
    public const string SetLimit = "set-limit";
    public const string LimitReached = "limit-reached";
    public const string Apply = "apply";

    /// <summary>Temporarily allow a blocked site (always needs a challenge).</summary>
    public const string Unlock = "unlock";

    /// <summary>Answer a challenge: <see cref="PipeRequest.ChallengeId"/> + <see cref="PipeRequest.Answer"/>.</summary>
    public const string Confirm = "confirm";

    /// <summary>Cancel a pending change (<see cref="PipeRequest.PendingId"/>), or all of them.</summary>
    public const string Cancel = "cancel";

    /// <summary>End a temporary unlock early.</summary>
    public const string Relock = "relock";

    // Syncing with the phone (see Sync.cs). sync-join takes the code in Answer.
    public const string SyncStatus = "sync-status";
    public const string SyncNew = "sync-new";
    public const string SyncJoin = "sync-join";
    public const string SyncOff = "sync-off";
    public const string SyncNow = "sync-now";
}

public sealed record PipeRequest(
    string Command,
    string? Domain = null,
    List<string>? Subdomains = null,
    int? LimitMinutes = null,
    bool? Enabled = null,
    int? Minutes = null,
    string? ChallengeId = null,
    string? Answer = null,
    string? PendingId = null);

/// <summary>Text to type before a loosening is accepted.</summary>
public sealed record Challenge(string Id, string Text, string Description, int DelayMinutes);

public sealed record UnlockInfo(string Domain, DateTime UntilUtc);

public sealed record PendingInfo(string Id, string Description, DateTime ActivateAtUtc);

public sealed record PipeResponse(
    bool Ok,
    string Message,
    RuleSet? Rules = null,
    List<string>? LimitReached = null,
    int BlockedHostCount = 0,
    Challenge? Challenge = null,
    List<UnlockInfo>? Unlocked = null,
    List<PendingInfo>? Pending = null,
    SyncInfo? Sync = null)
{
    public static PipeResponse Error(string message) => new(false, message);
}

public static class PipeClient
{
    public const string PipeName = "WebBlocker";

    /// <summary>Sends one request. Returns null if the service isn't running.</summary>
    public static PipeResponse? TrySend(PipeRequest request, int timeoutMs = 1500)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            pipe.Connect(timeoutMs);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
            writer.WriteLine(JsonSerializer.Serialize(request, JsonFiles.Compact));
            var line = reader.ReadLine();
            return line is null ? null : JsonSerializer.Deserialize<PipeResponse>(line, JsonFiles.Compact);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
