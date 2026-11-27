param([string]$Exe)
# FS Browser smoke test via Windows UI Automation. Read-only against local test pages.
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
$ErrorActionPreference = 'Stop'
$results = [System.Collections.Generic.List[object]]::new()
Add-Type -Namespace W -Name U -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h); [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);'
function Report($id, $name, $ok, $detail) { $results.Add([pscustomobject]@{ Id = $id; Check = $name; Result = $(if ($ok) { 'PASS' } else { 'FAIL' }); Detail = $detail }) }
function Root { [System.Windows.Automation.AutomationElement]::RootElement }
function ById($el, $id) {
    $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    $el.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c)
}
function WaitFor([scriptblock]$cond, [int]$ms = 8000) { $sw = [Diagnostics.Stopwatch]::StartNew(); while ($sw.ElapsedMilliseconds -lt $ms) { try { $r = & $cond; if ($r) { return $r } } catch {}; Start-Sleep -Milliseconds 200 }; return $null }
function Keys($k) { [System.Windows.Forms.SendKeys]::SendWait($k); Start-Sleep -Milliseconds 300 }
function Visible($el) { $el -and -not $el.Current.IsOffscreen -and $el.Current.BoundingRectangle.Height -gt 0 }

$p = Start-Process $Exe -PassThru
function Front { [W.U]::ShowWindow($p.MainWindowHandle, 9) | Out-Null; [W.U]::SetForegroundWindow($p.MainWindowHandle) | Out-Null; Start-Sleep -Milliseconds 300 }
$win = WaitFor { $p.Refresh(); if ($p.MainWindowHandle -ne 0) { [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle) } } 20000
Report 'S1' 'App starts and shows its window' ($null -ne $win) "pid $($p.Id)"
if (-not $win) { $results | Format-Table -AutoSize; exit 1 }
Start-Sleep 4
Front

function Navigate($text) {
    $box = ById $win 'AddressBox'
    $box.SetFocus(); Start-Sleep -Milliseconds 200
    Keys '^a'; [System.Windows.Forms.SendKeys]::SendWait($text); Start-Sleep -Milliseconds 200; Keys '{ENTER}'
}
function AddressText { (ById $win 'AddressBox').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value }
function TabCount { $strip = WaitFor { ById $win 'TabStrip' } 5000; if (-not $strip) { return -1 }; $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem); $strip.FindAll([System.Windows.Automation.TreeScope]::Children, $c).Count }

# S2: host:port typed into the address bar opens the site (audit fix #1)
Navigate 'localhost:8080'
$ok = WaitFor { (AddressText) -like 'http://localhost:8080*' } 10000
Report 'S2' 'Typing localhost:8080 opens the site (not a search)' ([bool]$ok) (AddressText)

# S3: a server 404 shows the site's page, not our error screen
Navigate 'localhost:8080/does-not-exist'
Start-Sleep 3
$err = ById $win 'ErrorDetailsText'
Report 'S3' '404 page is shown, no "couldn''t be reached" screen' (-not (Visible $err)) (AddressText)

# S4: suspicious punycode host is blocked
Navigate 'http://xn--pple-43d.com/'
$blocked = WaitFor { $b = ById $win 'BlockedHostText'; if (Visible $b) { $b } } 6000
Report 'S4' 'Lookalike (IDN) site is blocked' ($null -ne $blocked) ''
$back = ById $win 'BlockedOverlay'
Navigate 'localhost:8080'
Start-Sleep 2

# S5: self-signed HTTPS is blocked with no click-through
Navigate 'https://localhost:8443/'
$certErr = WaitFor { $e = ById $win 'ErrorDetailsText'; if (Visible $e) { $e } } 8000
$detail = if ($certErr) { (ById $win 'ErrorDetailsText').Current.Name } else { 'no error screen (8443 needs openssl)' }
Report 'S5' 'Invalid certificate is blocked' ($null -ne $certErr) $detail
Navigate 'localhost:8080'; Start-Sleep 2

# S6: new tab (Ctrl+T) adds a tab and does NOT pop the suggestions open
$before = TabCount
Keys '^t'; Start-Sleep 2
$after = TabCount
$sugg = ById $win 'SuggestionsListView'
Report 'S6' 'Ctrl+T opens a new tab' ($after -eq $before + 1) "$before -> $after tabs"
Report 'S7' 'New tab does not pop the suggestions list open' (-not (Visible $sugg)) ''

# S8: typing on a new tab hands off to the address bar with suggestions
Keys 'loc'; Start-Sleep 1.5
$sugg = ById $win 'SuggestionsListView'
Report 'S8' 'Typing shows suggestions' (Visible $sugg) (AddressText)
Keys '{ESC}'; Start-Sleep 0.5

# S9: switching tabs by clicking (selection) is immediate
$strip = WaitFor { ById $win 'TabStrip' } 5000
$c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
$items = $strip.FindAll([System.Windows.Automation.TreeScope]::Children, $c)
$sw = [Diagnostics.Stopwatch]::StartNew()
$items[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
$sel = WaitFor { $items[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected } 3000
$ms = $sw.ElapsedMilliseconds
Report 'S9' 'Switching to another tab works' ([bool]$sel) "${ms} ms (address: $(AddressText))"

# S10: Ctrl+W closes a tab (with close animation)
$before = TabCount
Keys '^w'; Start-Sleep 1.5
$after = TabCount
Report 'S10' 'Ctrl+W closes a tab' ($after -eq $before - 1) "$before -> $after tabs"

# S11: rapid tab churn doesn't hang the UI
for ($i = 0; $i -lt 5; $i++) { Keys '^t' }
Start-Sleep 1
for ($i = 0; $i -lt 5; $i++) { Keys '^w' }
Start-Sleep 2
$p.Refresh()
Report 'S11' 'Open/close 5 tabs quickly: app stays responsive' ($p.Responding -and -not $p.HasExited) "$(TabCount) tabs left"

# S12: memory snapshot
$wv = Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'" | Where-Object { $_.CommandLine -match 'FSBrowser' }
$wvMb = [int](($wv | ForEach-Object { (Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue).WorkingSet64 } | Measure-Object -Sum).Sum / 1MB)
$p.Refresh()
Report 'S12' 'Memory (info)' $true "app $([int]($p.WorkingSet64/1MB)) MB, WebView2 $($wv.Count) procs $wvMb MB"

# S13: clean shutdown
$p.CloseMainWindow() | Out-Null
$exited = $p.WaitForExit(10000)
Report 'S13' 'App closes cleanly' $exited "exit code $(if ($exited) { $p.ExitCode } else { 'still running' })"
if (-not $exited) { $p.Kill() }

$results | Format-Table -AutoSize | Out-String -Width 200




