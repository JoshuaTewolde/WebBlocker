using WebBlocker.Agent;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var open = args.Contains("--open", StringComparer.OrdinalIgnoreCase);

        // One agent per signed-in user. A second copy started with --open (by "weblock" or
        // the Start menu) asks the running one to show its window, then exits.
        using var mutex = new Mutex(initiallyOwned: true, @"Local\WebBlocker.Agent", out var isFirst);
        if (!isFirst)
        {
            if (open && EventWaitHandle.TryOpenExisting(TrayContext.OpenEventName, out var signal))
                using (signal) signal.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext(open));
    }
}
