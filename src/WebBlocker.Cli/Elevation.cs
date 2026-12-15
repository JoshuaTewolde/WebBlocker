using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace WebBlocker.Cli;

/// <summary>
/// Changing the hosts file needs administrator rights. Rather than making every command
/// ask, commands that change things relaunch this program elevated (one Windows prompt),
/// and print what the elevated copy wrote.
/// </summary>
internal static class Elevation
{
    public const string ChildFlag = "--elevated-child";

    public static bool IsAdmin() =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public static int RelaunchElevated(IEnumerable<string> args, string appData)
    {
        var log = Path.GetTempFileName();
        try
        {
            var (exe, prefix) = SelfCommand();
            var childArgs = prefix.Concat([ChildFlag, log, "--appdata", appData]).Concat(args);
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = string.Join(' ', childArgs.Select(Quote)),
            };

            Console.WriteLine("Asking Windows for administrator rights...");
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            Console.Write(File.ReadAllText(log));
            return p.ExitCode;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            Console.Error.WriteLine("Cancelled: administrator rights were not granted, so nothing changed.");
            return 2;
        }
        finally
        {
            File.Delete(log);
        }
    }

    // When started as "dotnet webblocker.dll", relaunch the same way.
    private static (string exe, string[] prefix) SelfCommand()
    {
        var exe = Environment.ProcessPath!;
        return Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? (exe, [typeof(Elevation).Assembly.Location])
            : (exe, []);
    }

    /// <summary>Quotes one argument using the rules Windows programs parse command lines with.</summary>
    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0) return arg;
        var sb = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') sb.Append('\\', backslashes * 2 + 1).Append('"');
            else sb.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        return sb.Append('\\', backslashes * 2).Append('"').ToString();
    }
}
