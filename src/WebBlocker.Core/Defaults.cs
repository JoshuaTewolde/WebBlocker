namespace WebBlocker.Core;

/// <summary>Builds a ServiceCore on the real files in C:\ProgramData\WebBlocker and the real hosts file.</summary>
public static class Defaults
{
    public static ServiceCore CreateServiceCore() =>
        new(new RulesStore(RulesStore.DefaultPath), new StateStore(StateStore.DefaultPath),
            new HostsFileManager(), new EventLog(EventLog.DefaultPath));
}
