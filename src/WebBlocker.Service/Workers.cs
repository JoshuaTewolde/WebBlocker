using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WebBlocker.Core;

namespace WebBlocker.Service;

/// <summary>Answers requests from the CLI and tray agent, one JSON line per connection.</summary>
public sealed class PipeServer(ServiceCore core, SyncManager sync, ILogger<PipeServer> log) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = JsonFiles.Compact;


    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // Make sure the hosts file matches the rules when the service starts.
        try { core.Apply(); } catch (Exception e) { log.LogError(e, "Initial apply failed"); }

        while (!stop.IsCancellationRequested)
        {
            var pipe = CreatePipe();
            try
            {
                await pipe.WaitForConnectionAsync(stop);
                _ = Task.Run(() => ServeAsync(pipe, stop), stop);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                break;
            }
            catch (Exception e)
            {
                log.LogError(e, "Pipe accept failed");
                await pipe.DisposeAsync();
                await Task.Delay(500, stop);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line is null) return;

                PipeResponse response;
                try
                {
                    var request = JsonSerializer.Deserialize<PipeRequest>(line, Json);
                    response = request is null ? PipeResponse.Error("Empty request.")
                        : request.Command == Commands.SyncNow ? await SyncNowAsync(stop)
                        : request.Command.StartsWith("sync-", StringComparison.Ordinal) ? Pair(request)
                        : core.Handle(request);
                }
                catch (JsonException)
                {
                    response = PipeResponse.Error("Malformed request.");
                }
                await writer.WriteLineAsync(JsonSerializer.Serialize(response, Json));
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                // Client went away or took too long.
            }
            catch (Exception e)
            {
                log.LogError(e, "Request failed");
            }
        }
    }

    private PipeResponse Pair(PipeRequest request)
    {
        var response = sync.Handle(request);
        if (request.Command is Commands.SyncNew or Commands.SyncJoin) sync.Poke();
        return response;
    }

    private async Task<PipeResponse> SyncNowAsync(CancellationToken stop)
    {
        if (!sync.IsPaired) return sync.Status("Sync is off. Pair first: webblocker sync new");
        await sync.RunOnceAsync(stop);
        var status = sync.Status("Synced.");
        return status.Sync?.LastError is { } error ? status with { Ok = false, Message = "Sync failed: " + error } : status;
    }

    /// <summary>
    /// Signed-in users may connect (that's how the CLI and tray agent change rules without
    /// an admin prompt). Requests can only add or remove WebBlocker's own block entries.
    /// </summary>
    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(PipeClient.PipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }
}

/// <summary>
/// Every few seconds: carries out loosenings whose waiting period is over, and ends unlocks
/// and "daily limit used up" blocks that have run out.
/// </summary>
public sealed class Scheduler(ServiceCore core, ILogger<Scheduler> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stop))
        {
            try
            {
                if (core.Tick()) log.LogInformation("Pending changes / expiries applied");
            }
            catch (Exception e)
            {
                log.LogError(e, "Scheduler tick failed");
            }
        }
    }
}

/// <summary>Syncs rules with the phone every 2 minutes, and soon after any rule change.</summary>
public sealed class SyncWorker(SyncManager sync, ILogger<SyncWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), stop);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (sync.IsPaired) await sync.RunOnceAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                log.LogError(e, "Sync failed");
            }
            await sync.Wake.WaitAsync(TimeSpan.FromMinutes(2), stop);
            await Task.Delay(TimeSpan.FromSeconds(2), stop);   // let a burst of changes settle
        }
    }
}