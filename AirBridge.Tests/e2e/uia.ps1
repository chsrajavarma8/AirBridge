# Drives the real AirBridge window through Windows UI Automation (no test hooks in the app).
param(
  [Parameter(Mandatory)][int]$ProcessId,
  [Parameter(Mandatory)][string]$Action,
  [string]$Id = "",
  [string]$Name = "",
  [string]$Value = "",
  [int]$TimeoutMs = 10000
)
$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8   # names with ✓, …, emoji
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]

Add-Type @'
using System; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class AbWin {
  delegate bool P(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(P p, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  public static List<IntPtr> Visible(uint pid) {
    var list = new List<IntPtr>();
    EnumWindows((h, l) => { uint id; GetWindowThreadProcessId(h, out id); if (id == pid && IsWindowVisible(h)) list.Add(h); return true; }, IntPtr.Zero);
    return list;
  }
}
'@
# Top-level windows of the process (EnumWindows: the UIA root's child list can omit owned dialogs).
function Get-Windows {
  foreach ($h in [AbWin]::Visible([uint32]$ProcessId)) {
    try { $AE::FromHandle($h) } catch { }
  }
}
function Find-One([string]$id, [string]$name) {
  $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
  do {
    foreach ($w in Get-Windows) {
      $cond = if ($id) { New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $id) }
              else { New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $name) }
      $el = $w.FindFirst($TS::Descendants, $cond)
      if ($el) { return $el }
    }
    Start-Sleep -Milliseconds 150
  } while ([DateTime]::UtcNow -lt $deadline)
  throw "Element not found: id='$id' name='$name'"
}
function Pattern($el, $p) { $el.GetCurrentPattern($p) }

switch ($Action) {
  "exists" {
    try { $null = Find-One $Id $Name; "true" } catch { "false" }
  }
  "visible" {
    try { $el = Find-One $Id $Name; (-not $el.Current.IsOffscreen).ToString().ToLower() } catch { "false" }
  }
  "invoke" {
    $el = Find-One $Id $Name
    $patterns = @($el.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName })
    if ($patterns -contains "InvokePatternIdentifiers.Pattern") { (Pattern $el ([System.Windows.Automation.InvokePattern]::Pattern)).Invoke() }
    elseif ($patterns -contains "SelectionItemPatternIdentifiers.Pattern") { (Pattern $el ([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select() }
    else { (Pattern $el ([System.Windows.Automation.TogglePattern]::Pattern)).Toggle() }
    "ok"
  }
  "describe" {
    $el = Find-One $Id $Name
    "$($el.Current.ControlType.ProgrammaticName) name='$($el.Current.Name)' class='$($el.Current.ClassName)' offscreen=$($el.Current.IsOffscreen) enabled=$($el.Current.IsEnabled)"
    ($el.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }) -join ","
  }
  "toggle" {
    $el = Find-One $Id $Name
    $tp = Pattern $el ([System.Windows.Automation.TogglePattern]::Pattern)
    $want = if ($Value) { $Value -eq "on" } else { $null }
    if ($null -eq $want -or (($tp.Current.ToggleState -eq "On") -ne $want)) { $tp.Toggle() }
    $tp.Current.ToggleState.ToString()
  }
  "text" {
    $el = Find-One $Id $Name
    if ([bool]$el.GetCurrentPropertyValue([System.Windows.Automation.AutomationElement]::IsValuePatternAvailableProperty)) {
      (Pattern $el ([System.Windows.Automation.ValuePattern]::Pattern)).Current.Value
    } else { $el.Current.Name }
  }
  "setvalue" {
    $el = Find-One $Id $Name
    (Pattern $el ([System.Windows.Automation.ValuePattern]::Pattern)).SetValue($Value)
    "ok"
  }
  "select" {
    # ComboBox: expand, pick the item whose name matches, collapse.
    $el = Find-One $Id $Name
    $ec = Pattern $el ([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $ec.Expand(); Start-Sleep -Milliseconds 400
    $item = $null
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    do {
      foreach ($w in Get-Windows) {
        $cond = New-Object System.Windows.Automation.AndCondition(
          (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)),
          (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $Value)))
        $item = $w.FindFirst($TS::Descendants, $cond)
        if ($item) { break }
      }
      if (-not $item) { Start-Sleep -Milliseconds 150 }
    } while (-not $item -and [DateTime]::UtcNow -lt $deadline)
    if (-not $item) { throw "Combo item '$Value' not found" }
    (Pattern $item ([System.Windows.Automation.SelectionItemPattern]::Pattern)).Select()
    # Selecting can rebuild the list (e.g. a language change re-localises it); make sure the drop-down really closes,
    # because an open light-dismiss popup hides the rest of the window from UI Automation.
    for ($i = 0; $i -lt 10; $i++) {
      Start-Sleep -Milliseconds 300
      try {
        $el = Find-One $Id $Name
        $ec = Pattern $el ([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
        if ($ec.Current.ExpandCollapseState -eq "Collapsed") { break }
        $ec.Collapse()
      } catch { }
    }
    "ok"
  }
  "typeInDialogEdit" {
    # Fill the n-th (Name = index) password/edit box of an open dialog.
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    do {
      $edits = @()
      foreach ($w in Get-Windows) {
        $cond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
        $edits += @($w.FindAll($TS::Descendants, $cond))
      }
      $pw = @($edits | Where-Object { $_.Current.IsPassword })
      if ($pw.Count -gt [int]$Name) { break }
      Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    $target = $pw[[int]$Name]
    $patterns = @($target.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName })
    if ($patterns -contains "ValuePatternIdentifiers.Pattern") {
      # Independent of keyboard focus (another window may be in front).
      (Pattern $target ([System.Windows.Automation.ValuePattern]::Pattern)).SetValue($Value)
    } else {
      $target.SetFocus()
      Add-Type -AssemblyName System.Windows.Forms
      [System.Windows.Forms.SendKeys]::SendWait($Value)
    }
    "ok"
  }
  "pickFile" {
    # The native Open dialog shown by the app. Win32 messages (no focus or keystrokes needed):
    # WM_SETTEXT on the File name edit (control 1148, inside ComboBoxEx32/ComboBox), then BM_CLICK on Open (id 1).
    Add-Type @'
using System; using System.Runtime.InteropServices; using System.Text;
public static class AbDlg {
  [DllImport("user32.dll")] public static extern IntPtr GetDlgItem(IntPtr h, int id);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, string l);
  [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
  public static IntPtr FileNameEdit(IntPtr dlg) {
    IntPtr box = GetDlgItem(dlg, 1148);                       // ComboBoxEx32 (or a plain Edit)
    if (box == IntPtr.Zero) return GetDlgItem(dlg, 1152);     // folder picker: the "Folder:" Edit
    IntPtr combo = FindWindowEx(box, IntPtr.Zero, "ComboBox", null);
    IntPtr edit = FindWindowEx(combo != IntPtr.Zero ? combo : box, IntPtr.Zero, "Edit", null);
    return edit != IntPtr.Zero ? edit : box;
  }
}
'@
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    $dlg = $null; $edit = [IntPtr]::Zero
    do {
      $dlg = Get-Windows | Where-Object { $_.Current.ClassName -eq "#32770" } | Select-Object -First 1
      if ($dlg) { $edit = [AbDlg]::FileNameEdit([IntPtr]$dlg.Current.NativeWindowHandle) }
      if ($edit -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 200 }
    } while ($edit -eq [IntPtr]::Zero -and [DateTime]::UtcNow -lt $deadline)
    if ($edit -eq [IntPtr]::Zero) { throw "File dialog not found" }
    $hwnd = [IntPtr]$dlg.Current.NativeWindowHandle
    Start-Sleep -Milliseconds 500
    [void][AbDlg]::SendMessage($edit, 0x000C, [IntPtr]::Zero, $Value)          # WM_SETTEXT
    Start-Sleep -Milliseconds 200
    [void][AbDlg]::SendMessage([AbDlg]::GetDlgItem($hwnd, 1), 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)  # BM_CLICK on Open
    $gone = [DateTime]::UtcNow.AddSeconds(10)
    while ([AbDlg]::IsWindow($hwnd) -and [DateTime]::UtcNow -lt $gone) { Start-Sleep -Milliseconds 200 }
    if ([AbDlg]::IsWindow($hwnd)) {
      & (Join-Path $PSScriptRoot "shot.ps1") -Hwnd $hwnd.ToInt64() -Out (Join-Path $PSScriptRoot "artifacts\picker-failed.png") | Out-Null
      [void][AbDlg]::PostMessage($hwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)  # WM_CLOSE: never leave a modal dialog behind
      throw "File dialog did not accept the path"
    }
    "ok"
  }
  "dlgdump" {
    Start-Sleep -Milliseconds $TimeoutMs
    foreach ($w in Get-Windows) { if ($w.Current.ClassName -eq "#32770") {
      $w.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition) |
        Where-Object { $_.Current.ControlType.ProgrammaticName -match "Edit|ComboBox|Button" -and $_.Current.AutomationId -notmatch "^System\." } |
        ForEach-Object { "{0} | {1} | {2} | focusable={3} | patterns={4}" -f $_.Current.AutomationId, $_.Current.ControlType.ProgrammaticName, $_.Current.Name, $_.Current.IsKeyboardFocusable, (($_.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName -replace 'Identifiers.Pattern','' }) -join ',') } } }
  }
  "close" {
    foreach ($w in Get-Windows) { (Pattern $w ([System.Windows.Automation.WindowPattern]::Pattern)).Close() }
    "ok"
  }
  "windowCount" {
    @(Get-Windows | Where-Object { $_.Current.ClassName -eq "WinUIDesktopWin32WindowClass" }).Count
  }
  "dump" {
    foreach ($w in Get-Windows) {
      $all = $w.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
      foreach ($e in $all) { if ($e.Current.AutomationId) { "{0}`t{1}`t{2}" -f $e.Current.AutomationId, $e.Current.ControlType.ProgrammaticName, $e.Current.Name } }
    }
  }
  "names" {
    # Every named element (type and name): for windows whose controls carry no AutomationId.
    foreach ($w in Get-Windows) {
      $all = $w.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
      foreach ($e in $all) { if ($e.Current.Name) { "{0}`t{1}" -f ($e.Current.ControlType.ProgrammaticName -replace 'ControlType\.',''), $e.Current.Name } }
    }
  }
  default { throw "Unknown action $Action" }
}
