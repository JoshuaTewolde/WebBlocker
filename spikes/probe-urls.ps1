# Feasibility probe: can we read the current URL from each browser's address bar
# using Windows UI Automation (no extensions)? Run with Windows PowerShell 5.1:
#   powershell -NoProfile -ExecutionPolicy Bypass -File spikes\probe-urls.ps1
param([switch]$Watch)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class Fg {
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
}
"@
# Opera GX doesn't expose its UI through UI Automation, but does through the
# older MSAA interface: the URL is a text node (role 42) named "Address field".
Add-Type -ReferencedAssemblies Accessibility @"
using System; using System.Runtime.InteropServices; using Accessibility;
public static class Msaa {
  [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(IntPtr h, int id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAccessible acc);
  [DllImport("oleacc.dll")] static extern int AccessibleChildren(IAccessible p, int start, int count, [Out] object[] kids, out int got);
  public static string FindValue(IntPtr hwnd, string name) {
    Guid g = new Guid("618736e0-3c3d-11cf-810c-00aa00389b71"); IAccessible root;
    if (AccessibleObjectFromWindow(hwnd, -4, ref g, out root) != 0) return null;
    return Walk(root, name, 0);
  }
  static string Walk(IAccessible a, string name, int depth) {
    if (a == null || depth > 40) return null;
    try { if (name.Equals(a.get_accName(0))) return a.get_accValue(0); } catch {}
    int n = 0; try { n = a.accChildCount; } catch {}
    if (n == 0) return null;
    var kids = new object[n]; int got;
    if (AccessibleChildren(a, 0, n, kids, out got) != 0) return null;
    for (int i = 0; i < got; i++) { var r = Walk(kids[i] as IAccessible, name, depth + 1); if (r != null) return r; }
    return null;
  }
}
"@

$AE   = [System.Windows.Automation.AutomationElement]
$TS   = [System.Windows.Automation.TreeScope]
$Cond = [System.Windows.Automation.PropertyCondition]
$editCond = New-Object $Cond ($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
$browsers = @('chrome', 'firefox', 'opera', 'msedge')

$ffUrlCond = New-Object $Cond ($AE::AutomationIdProperty, 'urlbar-input')

function Get-AddressBarValue($win, $procName) {
  if ($procName -eq 'opera') {
    $v = [Msaa]::FindValue([IntPtr]$win.Current.NativeWindowHandle, 'Address field')
    return [pscustomobject]@{ Name = 'Address field (MSAA)'; AutomationId = ''; Value = $v }
  }
  if ($procName -eq 'firefox') {
    # Firefox's URL bar is a ComboBox, not an Edit.
    $e = $win.FindFirst($TS::Descendants, $ffUrlCond)
    if ($e) {
      try {
        $vp = $e.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        return [pscustomobject]@{ Name = $e.Current.Name; AutomationId = 'urlbar-input'; Value = $vp.Current.Value }
      } catch { }
    }
    return $null
  }
  # Chromium (Chrome/Edge): address bar is the first Edit with a ValuePattern.
  $edits = $win.FindAll($TS::Descendants, $editCond)
  foreach ($e in $edits) {
    try {
      $vp = $e.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
      return [pscustomobject]@{ Name = $e.Current.Name; AutomationId = $e.Current.AutomationId; Value = $vp.Current.Value }
    } catch { }
  }
  return $null
}

function Probe-All {
  $root = $AE::RootElement
  $wins = $root.FindAll($TS::Children, [System.Windows.Automation.Condition]::TrueCondition)
  foreach ($w in $wins) {
    $procName = $null
    try { $procName = (Get-Process -Id $w.Current.ProcessId -ErrorAction Stop).ProcessName } catch { continue }
    if ($browsers -notcontains $procName) { continue }
    $title = $w.Current.Name
    if ([string]::IsNullOrWhiteSpace($title)) { continue }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $bar = Get-AddressBarValue $w $procName
    $sw.Stop()
    [pscustomobject]@{
      Browser = $procName
      Title   = $title
      BarName = $bar.Name
      BarId   = $bar.AutomationId
      URL     = $bar.Value
      Ms      = $sw.ElapsedMilliseconds
    }
  }
}

if ($Watch) {
  # Print the foreground browser's URL once a second (Ctrl+C to stop).
  while ($true) {
    $h = [Fg]::GetForegroundWindow(); $pid2 = 0
    [void][Fg]::GetWindowThreadProcessId($h, [ref]$pid2)
    $p = Get-Process -Id $pid2 -ErrorAction SilentlyContinue
    if ($p -and $browsers -contains $p.ProcessName) {
      $w = $AE::FromHandle($h)
      $bar = Get-AddressBarValue $w $p.ProcessName
      "{0:HH:mm:ss}  {1,-8} {2}  |  {3}" -f (Get-Date), $p.ProcessName, $bar.Value, $w.Current.Name
    }
    Start-Sleep -Milliseconds 1000
  }
} else {
  Probe-All | Format-List
}
