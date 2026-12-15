using WebBlocker.Core;
using WebBlocker.Service;

// Runs as a Windows service (LocalSystem), so it can write the hosts file without
// asking for administrator rights each time. The CLI and tray agent talk to it over
// the named pipe \\.\pipe\WebBlocker.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "WebBlocker");
builder.Services.AddSingleton(_ => Defaults.CreateServiceCore());
builder.Services.AddSingleton(sp =>
{
    var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("WebBlocker/1.0");
    var core = sp.GetRequiredService<ServiceCore>();
    var sync = new SyncManager(core, SyncSettings.DefaultPath, http);
    core.RulesChanged += sync.Poke;
    return sync;
});
builder.Services.AddHostedService<PipeServer>();
builder.Services.AddHostedService<Scheduler>();
builder.Services.AddHostedService<SyncWorker>();
builder.Build().Run();
