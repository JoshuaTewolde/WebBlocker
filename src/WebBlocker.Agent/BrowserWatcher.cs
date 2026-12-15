using System.Diagnostics;
using System.Windows.Automation;
using Accessibility;
using WebBlocker.Core;

namespace WebBlocker.Agent;

/// <summary>
/// Reads the address bar of the browser window in front, without extensions:
/// Chrome/Edge/Brave and Firefox through UI Automation, Opera GX through MSAA (it doesn't
/// expose its address bar to UI Automation). Call from one background (MTA) thread.
/// </summary>
internal sealed class BrowserWatcher
{
    private static readonly Dictionary<string, string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Chrome",
        ["msedge"] = "Edge",
        ["brave"] = "Brave",
        ["firefox"] = "Firefox",
        ["opera"] = "Opera",
    };

    private static readonly Condition FirefoxUrlBar =
        new PropertyCondition(AutomationElement.AutomationIdProperty, "urlbar-input");
    private static readonly Condition ChromiumUrlBar = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
        new PropertyCondition(AutomationElement.NameProperty, "Address and search bar"));
    private static readonly Condition AnyEdit =
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);

    /// <summary>The display name ("Chrome") for a browser process name ("chrome"), or null.</summary>
    public static string? DisplayName(string processName) => Browsers.GetValueOrDefault(processName);

    private readonly Dictionary<uint, string?> _processNames = [];
    private readonly Dictionary<nint, AutomationElement> _uiaCache = [];
    private readonly Dictionary<nint, IAccessible> _msaaCache = [];

    public BrowserSnapshot? ReadForeground()
    {
        var hwnd = Native.GetForegroundWindow();
        if (hwnd == 0) return null;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        var process = ProcessName(pid);
        if (process is null || !Browsers.TryGetValue(process, out var browser)) return null;

        PruneCaches();
        var (address, focused) = process.ToLowerInvariant() switch
        {
            "opera" => ReadOpera(hwnd),
            "firefox" => ReadUia(hwnd, FirefoxUrlBar, fallbackToAnyEdit: false),
            _ => ReadUia(hwnd, ChromiumUrlBar, fallbackToAnyEdit: true),
        };
        return new BrowserSnapshot(hwnd, browser, address, Native.WindowTitle(hwnd), focused);
    }

    private (string? address, bool focused) ReadUia(nint hwnd, Condition condition, bool fallbackToAnyEdit)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (!_uiaCache.TryGetValue(hwnd, out var bar))
                {
                    var window = AutomationElement.FromHandle(hwnd);
                    bar = window.FindFirst(TreeScope.Descendants, condition)
                          ?? (fallbackToAnyEdit ? window.FindFirst(TreeScope.Descendants, AnyEdit) : null);
                    // Firefox builds its accessibility tree only after the first request: try again next tick.
                    if (bar is null) return (null, false);
                    _uiaCache[hwnd] = bar;
                }
                var value = bar.GetCurrentPropertyValue(ValuePattern.ValueProperty) as string;
                var focused = bar.GetCurrentPropertyValue(AutomationElement.HasKeyboardFocusProperty) is true;
                return (value, focused);
            }
            catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
            {
                _uiaCache.Remove(hwnd);   // the window changed under us; look it up again
            }
        }
        return (null, false);
    }

    private (string? address, bool focused) ReadOpera(nint hwnd)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (!_msaaCache.TryGetValue(hwnd, out var field) || !IsOperaAddressField(field))
                {
                    _msaaCache.Remove(hwnd);
                    if (Native.AccessibleObjectFromWindow(hwnd, Native.OBJID_CLIENT, ref Native.IID_IAccessible, out var root) != 0 || root is null)
                        return (null, false);
                    field = FindByName(root, "Address field", 0);
                    if (field is null) return (null, false);
                    _msaaCache[hwnd] = field;
                }
                var value = field.get_accValue(0);
                var state = field.get_accState(0) is int s ? s : 0;
                return (value, (state & Native.STATE_SYSTEM_FOCUSED) != 0);
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or ArgumentException or InvalidCastException)
            {
                _msaaCache.Remove(hwnd);
            }
        }
        return (null, false);
    }

    private static bool IsOperaAddressField(IAccessible field)
    {
        try { return field.get_accName(0) == "Address field"; } catch { return false; }
    }

    private static IAccessible? FindByName(IAccessible node, string name, int depth)
    {
        if (depth > 40) return null;
        try { if (node.get_accName(0) == name) return node; } catch { }

        int count;
        try { count = node.accChildCount; } catch { return null; }
        if (count == 0) return null;

        var children = new object[count];
        if (Native.AccessibleChildren(node, 0, count, children, out var got) != 0) return null;
        for (var i = 0; i < got; i++)
            if (children[i] is IAccessible child && FindByName(child, name, depth + 1) is { } found)
                return found;
        return null;
    }

    private string? ProcessName(uint pid)
    {
        if (_processNames.TryGetValue(pid, out var name)) return name;
        try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; }
        catch (ArgumentException) { name = null; }
        if (_processNames.Count > 200) _processNames.Clear();
        _processNames[pid] = name;
        return name;
    }

    private void PruneCaches()
    {
        if (_uiaCache.Count + _msaaCache.Count < 32) return;
        foreach (var h in _uiaCache.Keys.Where(h => !Native.IsWindow(h)).ToList()) _uiaCache.Remove(h);
        foreach (var h in _msaaCache.Keys.Where(h => !Native.IsWindow(h)).ToList()) _msaaCache.Remove(h);
    }
}
