using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;
using WebBlocker.Core;

namespace WebBlocker.Cli;

/// <summary>
/// Installs WebBlocker into C:\Program Files\WebBlocker: the service (needs admin, done
/// in an elevated copy of this program) and, for the signed-in user, the tray app at login
/// and "webblocker" on the PATH.
/// </summary>
internal static class Installer
{
    public const string SystemInstallCommand = "install-system";
    public const string SystemUninstallCommand = "uninstall-system";

    private const string ServiceName = "WebBlocker";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "WebBlocker";
    private const string AgentExe = "WebBlocker.Agent.exe";
    private const string ServiceExe = "WebBlocker.Service.exe";

    public static string InstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WebBlocker");

    // ---- Install ---------------------------------------------------------------------------

    public static int Install(string appData)
    {
        var source = AppContext.BaseDirectory;
        foreach (var exe in new[] { AgentExe, ServiceExe })
            if (!File.Exists(Path.Combine(source, exe)))
                return global::Cli.Fail($"{exe} is missing next to webblocker.exe. Build with .\\build.ps1 and run install from artifacts\\WebBlocker.");

        var code = Elevation.IsAdmin()
            ? InstallSystem()
            : Elevation.RelaunchElevated([SystemInstallCommand], appData);
        if (code != 0) return code;

        InstallForUser();
        Console.WriteLine();
        Console.WriteLine("Installed. WebBlocker's tray icon is in the notification area (look under the ^ arrow).");
        Console.WriteLine("Open a new terminal and type 'weblock' for the menu (or 'webblocker help' for commands).");
        return 0;
    }

    /// <summary>The administrator part: copy files, register and start the service.</summary>
    public static int InstallSystem()
    {
        if (!Elevation.IsAdmin()) return global::Cli.Fail("install-system must run as administrator.");
        var source = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
        var target = InstallDir;

        StopService();
        StopAgents();

        if (!source.Equals(target, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"Copying files to {target}");
            CopyDirectory(source, target);
        }

        var serviceExe = Path.Combine(target, ServiceExe);
        if (ServiceExists())
            Sc("config", ServiceName, "binPath=", Quote(serviceExe), "start=", "auto");
        else
        {
            Sc("create", ServiceName, "binPath=", Quote(serviceExe), "start=", "auto", "DisplayName=", "WebBlocker");
            Sc("description", ServiceName, "Blocks websites and enforces daily time limits using the hosts file.");
        }
        // Restart automatically if it ever crashes.
        Sc("failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/60000");

        using var sc = new ServiceController(ServiceName);
        sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
        Console.WriteLine("Service installed and running.");
        return 0;
    }

    private static void InstallForUser()
    {
        var agent = Path.Combine(InstallDir, AgentExe);
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
            run.SetValue(RunValue, Quote(agent));
        Console.WriteLine("Tray app set to start when you sign in.");

        var path = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
        var parts = path.Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!parts.Contains(InstallDir, StringComparer.OrdinalIgnoreCase))
        {
            parts.Add(InstallDir);
            Environment.SetEnvironmentVariable("Path", string.Join(';', parts), EnvironmentVariableTarget.User);
            Console.WriteLine($"Added {InstallDir} to your PATH.");
        }

        try
        {
            CreateShortcut(StartMenuShortcut, agent, "--open", "WebBlocker: block sites and limit time on them");
            Console.WriteLine("Added WebBlocker to the Start menu.");
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Couldn't add a Start menu shortcut: {e.Message}");
        }

        Process.Start(new ProcessStartInfo(agent) { UseShellExecute = true, WorkingDirectory = InstallDir });
        Console.WriteLine("Tray app started.");
    }

    private static string StartMenuShortcut => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), "WebBlocker.lnk");

    private static void CreateShortcut(string path, string target, string arguments, string description)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("Windows Script Host isn't available.");
        var shell = Activator.CreateInstance(shellType)!;
        var link = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, [path])!;
        var t = link.GetType();
        void Set(string name, object value) => t.InvokeMember(name, System.Reflection.BindingFlags.SetProperty, null, link, [value]);
        Set("TargetPath", target);
        Set("Arguments", arguments);
        Set("WorkingDirectory", Path.GetDirectoryName(target)!);
        Set("Description", description);
        Set("IconLocation", target + ",0");
        t.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, link, null);
    }

    // ---- Uninstall -------------------------------------------------------------------------

    public static int Uninstall(string appData)
    {
        // Uninstalling removes every block, so it costs the most: a long text, then the wait.
        var settings = new RulesStore(RulesStore.DefaultPath).Load().Unlock;
        if (new RulesStore(RulesStore.DefaultPath).Load().Sites.Count > 0)
        {
            Console.WriteLine("Uninstalling removes all blocks. Type this to continue:");
            var text = System.Security.Cryptography.RandomNumberGenerator.GetString(
                ServiceCore.Alphabet, Math.Min(settings.MaxChallengeLength, settings.ChallengeLength * 2));
            if (!ChallengePrompt.TypeUntilMatch(text)) return global::Cli.Fail("Cancelled; nothing changed.");
            if (!ChallengePrompt.CountDown(TimeSpan.FromMinutes(settings.DelayMinutes), "Uninstalling"))
                return global::Cli.Fail("Cancelled; nothing changed.");
        }

        var code = Elevation.IsAdmin()
            ? UninstallSystem()
            : Elevation.RelaunchElevated([SystemUninstallCommand], appData);
        if (code != 0) return code;

        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            run?.DeleteValue(RunValue, throwOnMissingValue: false);

        var path = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? "";
        var parts = path.Split(';', StringSplitOptions.RemoveEmptyEntries)
                        .Where(p => !p.Equals(InstallDir, StringComparison.OrdinalIgnoreCase)).ToList();
        Environment.SetEnvironmentVariable("Path", string.Join(';', parts), EnvironmentVariableTarget.User);

        if (File.Exists(StartMenuShortcut)) File.Delete(StartMenuShortcut);

        var ff = new FirefoxDohManager(appData).Restore();
        if (ff.Count > 0) Console.WriteLine($"Removed the Firefox setting from {ff.Count} profiles (restart Firefox).");

        Console.WriteLine();
        Console.WriteLine("Uninstalled. Left in place, delete them by hand if you want:");
        Console.WriteLine($"  Program files: {InstallDir}");
        Console.WriteLine($"  Rules:         {AppPaths.SharedDir}");
        Console.WriteLine($"  History:       {AppPaths.UserDir}");
        return 0;
    }

    public static int UninstallSystem()
    {
        if (!Elevation.IsAdmin()) return global::Cli.Fail("uninstall-system must run as administrator.");
        StopService();
        StopAgents();
        if (ServiceExists())
        {
            Sc("delete", ServiceName);
            Console.WriteLine("Service removed.");
        }
        Defaults.CreateServiceCore().RemoveAllBlocks();
        Console.WriteLine("Removed WebBlocker's hosts entries.");
        return 0;
    }

    // ---- Helpers ---------------------------------------------------------------------------

    private static bool ServiceExists() =>
        ServiceController.GetServices().Any(s => s.ServiceName.Equals(ServiceName, StringComparison.OrdinalIgnoreCase));

    private static void StopService()
    {
        if (!ServiceExists()) return;
        using var sc = new ServiceController(ServiceName);
        if (sc.Status is ServiceControllerStatus.Stopped) return;
        sc.Stop();
        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
    }

    private static void StopAgents()
    {
        foreach (var p in Process.GetProcessesByName("WebBlocker.Agent"))
        {
            try { p.Kill(); p.WaitForExit(5000); } catch (Exception) { }
            p.Dispose();
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static void Sc(params string[] args)
    {
        var psi = new ProcessStartInfo("sc.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new IOException($"sc {string.Join(' ', args)} failed ({p.ExitCode}): {output.Trim()}");
    }

    private static string Quote(string path) => $"\"{path}\"";
}
