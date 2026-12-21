# Dev servers: a tray icon with on/off switches for local development servers.
#
# The project list is projects.json, next to this file. Each server runs hidden, its output goes to logs\<name>.log,
# and it is stopped by the process id this script started it with, never by name or port. A port that another
# program already uses is left alone.
#
#   Start:      double-click "Start Dev Servers.vbs" (no console window)
#   Self-test:  powershell -NoProfile -ExecutionPolicy Bypass -File DevServers.ps1 -SelfTest

param([switch]$SelfTest)

$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$ConfigFile = Join-Path $PSScriptRoot 'projects.json'
$StateFile  = Join-Path $PSScriptRoot 'state.json'
$LogDir     = Join-Path $PSScriptRoot 'logs'
$Launcher   = Join-Path $PSScriptRoot 'Start Dev Servers.vbs'
$StartupLnk = Join-Path ([Environment]::GetFolderPath('Startup')) 'Dev servers.lnk'

$script:Projects = @()
$script:Run = @{}      # project name -> what this script knows about its server
$script:Rows = @{}     # project name -> its controls in the panel
$script:Tray = $null
$script:Quitting = $false

# ---------------------------------------------------------------- projects and saved state

function New-RunState($p) {
  @{ Pid = 0; Started = $null; Want = $false; Status = 'Off'
     Restarts = (New-Object System.Collections.ArrayList)
     Keep = ($p.keepRunning -ne $false); AutoStart = ($p.startWithTray -eq $true) }
}

function Read-Projects {
  $list = @()
  try {
    $raw = [IO.File]::ReadAllText($ConfigFile) | ConvertFrom-Json
    foreach ($p in @($raw.projects)) {
      if (-not $p.name -or -not $p.folder -or -not $p.command) { continue }
      $list += $p
      if (-not $script:Run.ContainsKey($p.name)) { $script:Run[$p.name] = New-RunState $p }
    }
  } catch { Show-Note 'Dev servers' "projects.json could not be read: $($_.Exception.Message)" }
  # A server that is still on stays in the list until it is turned off, even if it was taken out of the file.
  foreach ($old in $script:Projects) {
    if (-not ($list | Where-Object { $_.name -eq $old.name }) -and (Test-Ours $script:Run[$old.name])) { $list += $old }
  }
  $script:Projects = $list
}

function Save-State {
  $o = [ordered]@{}
  foreach ($p in $script:Projects) {
    $r = $script:Run[$p.name]
    $o[$p.name] = [ordered]@{ pid = $r.Pid; started = $(if ($r.Started) { $r.Started.ToString('o') } else { $null })
                              keepRunning = $r.Keep; startWithTray = $r.AutoStart }
  }
  $tmp = "$StateFile.tmp"
  [IO.File]::WriteAllText($tmp, (ConvertTo-Json -InputObject $o -Depth 4), (New-Object Text.UTF8Encoding $false))
  Move-Item -Force $tmp $StateFile
}

function Read-State {
  if (-not (Test-Path $StateFile)) { return }
  try { $s = [IO.File]::ReadAllText($StateFile) | ConvertFrom-Json } catch { return }
  foreach ($p in $script:Projects) {
    $prop = $s.PSObject.Properties[$p.name]
    if (-not $prop) { continue }
    $e = $prop.Value; $r = $script:Run[$p.name]
    if ($null -ne $e.keepRunning) { $r.Keep = [bool]$e.keepRunning }
    if ($null -ne $e.startWithTray) { $r.AutoStart = [bool]$e.startWithTray }
    if ($e.pid -and $e.started) {
      $r.Pid = [int]$e.pid
      $r.Started = if ($e.started -is [datetime]) { $e.started } else { [datetime]::Parse($e.started, $null, [Globalization.DateTimeStyles]::RoundtripKind) }
      if (Test-Ours $r) { $r.Want = $true } else { $r.Pid = 0; $r.Started = $null }
    }
  }
}

# ---------------------------------------------------------------- starting and stopping

# True when the process this script started is still running. The start time guards against a reused process id.
function Test-Ours($r) {
  if (-not $r -or -not $r.Pid -or -not $r.Started) { return $false }
  $proc = Get-Process -Id $r.Pid -ErrorAction SilentlyContinue
  if (-not $proc) { return $false }
  try { return [math]::Abs(($proc.StartTime - $r.Started).TotalSeconds) -lt 2 } catch { return $false }
}

function Get-Listening {
  $set = @{}
  foreach ($ep in [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()) { $set[$ep.Port] = $true }
  $set
}

function Get-LogPath($p) { Join-Path $LogDir (($p.name -replace '[^\w.-]', '_') + '.log') }

function Start-Project($p) {
  $r = $script:Run[$p.name]
  if (Test-Ours $r) { return }
  if ($p.port -and (Get-Listening)[[int]$p.port]) {
    $r.Want = $false
    Show-Note "$($p.name) was not started" "Port $($p.port) is already used by another program."
    return
  }
  if (-not (Test-Path -LiteralPath $p.folder)) { $r.Want = $false; Show-Note "$($p.name) was not started" "Folder not found: $($p.folder)"; return }
  New-Item -ItemType Directory -Force $LogDir | Out-Null
  $log = Get-LogPath $p
  if ((Test-Path $log) -and (Get-Item $log).Length -gt 5MB) { Move-Item -Force $log "$log.old" }
  [IO.File]::AppendAllText($log, "`r`n===== $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') starting: $($p.command)`r`n")

  $psi = New-Object Diagnostics.ProcessStartInfo
  $psi.FileName = $env:ComSpec
  $psi.Arguments = '/d /s /c "' + $p.command + ' >> "' + $log + '" 2>&1"'
  $psi.WorkingDirectory = $p.folder
  $psi.UseShellExecute = $false
  $psi.CreateNoWindow = $true
  if ($p.env) { foreach ($v in $p.env.PSObject.Properties) { $psi.EnvironmentVariables[$v.Name] = [string]$v.Value } }
  try { $proc = [Diagnostics.Process]::Start($psi) } catch { $r.Want = $false; Show-Note "$($p.name) was not started" $_.Exception.Message; return }
  $r.Pid = $proc.Id; $r.Started = $proc.StartTime; $r.Want = $true
  Save-State
}

function Stop-Project($p) {
  $r = $script:Run[$p.name]
  $r.Want = $false
  if (Test-Ours $r) { & "$env:WINDIR\System32\taskkill.exe" /PID $r.Pid /T /F *> $null }
  $r.Pid = 0; $r.Started = $null
  Save-State
}

function Switch-Project($name) {
  $p = $script:Projects | Where-Object { $_.name -eq $name } | Select-Object -First 1
  if (-not $p) { return }
  if (Test-Ours $script:Run[$name]) { Stop-Project $p } else { $script:Run[$name].Restarts.Clear(); Start-Project $p }
  Update-All
}

# Called every few seconds: notices servers that stopped by themselves, and restarts them when asked to.
function Update-All {
  $listen = Get-Listening
  foreach ($p in $script:Projects) {
    $r = $script:Run[$p.name]
    $alive = Test-Ours $r
    if (-not $alive -and $r.Want) {
      $now = Get-Date
      $r.Restarts = [Collections.ArrayList]@($r.Restarts | Where-Object { ($now - $_).TotalMinutes -lt 5 })
      if ($r.Keep -and $r.Restarts.Count -lt 5) {
        [void]$r.Restarts.Add($now)
        Start-Project $p
        $alive = Test-Ours $r
        if ($alive) { Show-Note "$($p.name) stopped" 'It was started again.' }
        $listen = Get-Listening
      } else {
        $r.Want = $false; $r.Pid = 0; $r.Started = $null; Save-State
        Show-Note "$($p.name) stopped" $(if ($r.Keep) { 'It stopped 5 times in 5 minutes, so it was left off. Its log may say why.' } else { 'Its log may say why.' })
      }
    }
    $port = if ($p.port) { [int]$p.port } else { 0 }
    $r.Status =
      if ($alive) {
        if (-not $port -or $listen[$port]) { 'On' }
        elseif (((Get-Date) - $r.Started).TotalSeconds -gt 20) { 'NoAnswer' }
        else { 'Starting' }
      }
      elseif ($port -and $listen[$port]) { 'Taken' }
      else { 'Off' }
  }
  Update-Icon
  Update-Panel
}

function Get-StatusText($p, $r) {
  switch ($r.Status) {
    'On'       { 'On' }
    'Starting' { 'Starting...' }
    'NoAnswer' { 'On, not answering: see log' }
    'Taken'    { "Port $($p.port) used by another program" }
    default    { 'Off' }
  }
}

function Test-IsOn($r) { $r.Status -in 'On', 'Starting', 'NoAnswer' }

function Show-Note($title, $text) {
  if ($script:Tray) { $script:Tray.ShowBalloonTip(4000, $title, $text, [Windows.Forms.ToolTipIcon]::Info) }
  else { Write-Host "[note] $title - $text" }
}

function Invoke-Safe([scriptblock]$sb) { try { & $sb } catch { Show-Note 'Dev servers' $_.Exception.Message } }

# ---------------------------------------------------------------- self-test (no window)

if ($SelfTest) {
  $StateFile = Join-Path $env:TEMP 'devservers-selftest-state.json'
  $LogDir = Join-Path $env:TEMP 'devservers-selftest-logs'
  $script:fail = 0
  function Update-Icon {}   # no window in the self-test
  function Update-Panel {}
  function Assert-That($ok, $what) { if ($ok) { Write-Host "ok   $what" } else { Write-Host "FAIL $what"; $script:fail++ } }
  function Wait-Port($port, $up) {
    for ($i = 0; $i -lt 60; $i++) { if ([bool](Get-Listening)[$port] -eq $up) { return $true }; Start-Sleep -Milliseconds 250 }
    $false
  }
  $cmd = 'node -e "require(''http'').createServer((q,s)=>s.end(''ok'')).listen(process.env.PORT)"'
  $t = [pscustomobject]@{ name = 'selftest'; folder = $env:TEMP; command = $cmd; env = [pscustomobject]@{ PORT = '3199' }; port = 3199; keepRunning = $true }
  $t2 = [pscustomobject]@{ name = 'other'; folder = $env:TEMP; command = $cmd; env = [pscustomobject]@{ PORT = '3199' }; port = 3199 }
  $script:Projects = @($t, $t2)
  $script:Run['selftest'] = New-RunState $t
  $script:Run['other'] = New-RunState $t2
  $r = $script:Run['selftest']

  Assert-That (-not (Get-Listening)[3199]) 'port 3199 is free before the test'
  Start-Project $t
  Assert-That (Wait-Port 3199 $true) 'turning on starts the server'
  Assert-That (Test-Ours $r) 'it knows the process it started'
  $body = try { (New-Object Net.WebClient).DownloadString('http://127.0.0.1:3199') } catch { $_.Exception.Message }
  Assert-That ($body -eq 'ok') "the server answers (got '$body')"
  Update-All
  Assert-That ($r.Status -eq 'On') "status is On (got $($r.Status))"

  Start-Project $t2
  Assert-That (-not (Test-Ours $script:Run['other'])) 'a second server on a port in use is refused'
  Update-All
  Assert-That ($script:Run['other'].Status -eq 'Taken') "its status says the port is taken (got $($script:Run['other'].Status))"

  $firstPid = $r.Pid
  Get-CimInstance Win32_Process -Filter "ParentProcessId=$firstPid" | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
  for ($i = 0; $i -lt 40 -and (Test-Ours $r); $i++) { Start-Sleep -Milliseconds 250 }
  [void](Wait-Port 3199 $false)
  Update-All
  Assert-That ($r.Pid -and $r.Pid -ne $firstPid) 'a server that stops by itself is started again'
  Assert-That (Wait-Port 3199 $true) 'the restarted server listens'

  $state = [IO.File]::ReadAllText($StateFile) | ConvertFrom-Json
  Assert-That ($state.selftest.pid -eq $r.Pid) 'the process id is saved for the next start'

  $lastPid = $r.Pid
  Stop-Project $t
  Assert-That (Wait-Port 3199 $false) 'turning off frees the port'
  Start-Sleep -Milliseconds 500
  Assert-That (-not (Get-Process -Id $lastPid -ErrorAction SilentlyContinue)) 'no process is left behind'
  Assert-That ((Get-Content -Raw (Get-LogPath $t)) -match 'starting: node') 'the log records each start'

  Remove-Item -Force $StateFile -ErrorAction SilentlyContinue
  Remove-Item -Recurse -Force $LogDir -ErrorAction SilentlyContinue
  if ($script:fail) { Write-Host "$($script:fail) failed"; exit 1 } else { Write-Host 'all passed'; exit 0 }
}

# ---------------------------------------------------------------- one copy only

$created = $false
$mutex = New-Object Threading.Mutex($true, 'Local\DevServersTray', [ref]$created)
if (-not $created) {
  [Windows.Forms.MessageBox]::Show('Dev servers is already running. Its icon is by the clock (you may need to open the ^ arrow).', 'Dev servers') | Out-Null
  exit
}

try { Add-Type -Namespace DevServers -Name Native -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();'; [void][DevServers.Native]::SetProcessDPIAware() } catch {}
[Windows.Forms.Application]::EnableVisualStyles()

# ---------------------------------------------------------------- look

# Named $Theme, not $C: PowerShell names ignore case, so $C would clash with any $c.
$Theme = @{
  Bg = [Drawing.Color]::FromArgb(18, 21, 28); Surface = [Drawing.Color]::FromArgb(29, 34, 48); Border = [Drawing.Color]::FromArgb(50, 57, 73)
  Ink = [Drawing.Color]::FromArgb(236, 238, 243); Muted = [Drawing.Color]::FromArgb(139, 147, 165)
  Green = [Drawing.Color]::FromArgb(11, 122, 88); GreenText = [Drawing.Color]::FromArgb(52, 211, 153); Amber = [Drawing.Color]::FromArgb(245, 179, 11)
}
$Font = New-Object Drawing.Font('Segoe UI', 9)
$Bold = New-Object Drawing.Font('Segoe UI Semibold', 10)

function New-DotIcon([Drawing.Color]$fill, [Drawing.Color]$edge) {
  $bmp = New-Object Drawing.Bitmap 32, 32
  $g = [Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'; $g.Clear([Drawing.Color]::Transparent)
  $g.FillEllipse((New-Object Drawing.SolidBrush $fill), 4, 4, 24, 24)
  $g.DrawEllipse((New-Object Drawing.Pen $edge, 2), 4, 4, 24, 24)
  $g.Dispose()
  [Drawing.Icon]::FromHandle($bmp.GetHicon())
}
$IconOn  = New-DotIcon ([Drawing.Color]::FromArgb(16, 185, 129)) ([Drawing.Color]::FromArgb(6, 95, 70))
$IconOff = New-DotIcon ([Drawing.Color]::FromArgb(150, 156, 168)) ([Drawing.Color]::FromArgb(80, 86, 98))

function New-Pad($l, $t, $r, $b) { New-Object Windows.Forms.Padding $l, $t, $r, $b }

function New-Button($text, $tag, [scriptblock]$onClick) {
  $b = New-Object Windows.Forms.Button
  $b.Text = $text; $b.Tag = $tag; $b.AutoSize = $true; $b.FlatStyle = 'Flat'; $b.Cursor = 'Hand'
  $b.FlatAppearance.BorderColor = $Theme.Border; $b.BackColor = $Theme.Surface; $b.ForeColor = $Theme.Ink
  $b.Margin = New-Pad 4 6 4 6; $b.Padding = New-Pad 6 2 6 2
  $b.add_Click($onClick)
  $b
}

function New-Check($text, $tag, [bool]$checked, [scriptblock]$onChange) {
  $box = New-Object Windows.Forms.CheckBox
  $box.Text = $text; $box.Tag = $tag; $box.Checked = $checked; $box.AutoSize = $true; $box.ForeColor = $Theme.Muted
  $box.Margin = New-Pad 10 10 4 6
  $box.add_CheckedChanged($onChange)
  $box
}

# ---------------------------------------------------------------- panel

$form = New-Object Windows.Forms.Form
$form.Text = 'Dev servers'; $form.Font = $Font; $form.BackColor = $Theme.Bg; $form.ForeColor = $Theme.Ink
$form.FormBorderStyle = 'FixedSingle'; $form.MaximizeBox = $false; $form.MinimizeBox = $true
$form.StartPosition = 'Manual'; $form.AutoSize = $true; $form.AutoSizeMode = 'GrowAndShrink'; $form.Icon = $IconOn
$form.add_FormClosing({ param($s, $e) if (-not $script:Quitting -and $e.CloseReason -eq 'UserClosing') { $e.Cancel = $true; $form.Hide() } })

$table = New-Object Windows.Forms.TableLayoutPanel
$table.AutoSize = $true; $table.AutoSizeMode = 'GrowAndShrink'; $table.Padding = New-Pad 12 10 12 10; $table.ColumnCount = 7
$form.Controls.Add($table)

$onToggle = { param($s, $e) Invoke-Safe { Switch-Project $s.Tag } }
$onOpen = { param($s, $e) Invoke-Safe {
  $p = $script:Projects | Where-Object { $_.name -eq $s.Tag } | Select-Object -First 1
  if ($p.url) { Start-Process $p.url } else { Show-Note $p.name 'No url is set for it in projects.json.' } } }
$onLog = { param($s, $e) Invoke-Safe {
  $p = $script:Projects | Where-Object { $_.name -eq $s.Tag } | Select-Object -First 1
  $log = Get-LogPath $p
  if (Test-Path $log) { Start-Process notepad.exe -ArgumentList "`"$log`"" } else { Show-Note $p.name 'It has no log yet.' } } }
$onKeep = { param($s, $e) $script:Run[$s.Tag].Keep = $s.Checked; Invoke-Safe { Save-State } }
$onAuto = { param($s, $e) $script:Run[$s.Tag].AutoStart = $s.Checked; Invoke-Safe { Save-State } }
$onEdit = { param($s, $e) Start-Process notepad.exe -ArgumentList "`"$ConfigFile`"" }
$onReload = { param($s, $e) Invoke-Safe { Read-Projects; Read-State; Build-Panel; Update-All } }

function Build-Panel {
  $table.SuspendLayout()
  $table.Controls.Clear(); $table.RowStyles.Clear(); $table.RowCount = 0
  $script:Rows = @{}
  $row = 0
  if (-not $script:Projects.Count) {
    $none = New-Object Windows.Forms.Label
    $none.Text = 'No projects yet. Click "Edit list" to add one.'; $none.AutoSize = $true; $none.ForeColor = $Theme.Muted; $none.Margin = New-Pad 4 8 4 8
    $table.Controls.Add($none, 0, $row); $table.SetColumnSpan($none, 7); $row++
  }
  foreach ($p in $script:Projects) {
    $r = $script:Run[$p.name]
    $name = New-Object Windows.Forms.Label
    $name.AutoSize = $true; $name.Font = $Bold; $name.Margin = New-Pad 4 6 16 2
    $name.Text = $p.name + $(if ($p.url) { "`n" + ($p.url -replace '^https?://', '') } else { '' })
    $status = New-Object Windows.Forms.Label
    $status.AutoSize = $true; $status.Margin = New-Pad 4 10 12 4; $status.MinimumSize = New-Object Drawing.Size 150, 0
    $toggle = New-Button 'Turn on' $p.name $onToggle
    $toggle.MinimumSize = New-Object Drawing.Size 84, 0
    $table.Controls.Add($name, 0, $row)
    $table.Controls.Add($status, 1, $row)
    $table.Controls.Add($toggle, 2, $row)
    $table.Controls.Add((New-Button 'Open' $p.name $onOpen), 3, $row)
    $table.Controls.Add((New-Button 'Log' $p.name $onLog), 4, $row)
    $table.Controls.Add((New-Check 'Restart if it stops' $p.name $r.Keep $onKeep), 5, $row)
    $table.Controls.Add((New-Check 'Turn on with the tray' $p.name $r.AutoStart $onAuto), 6, $row)
    $script:Rows[$p.name] = @{ Status = $status; Toggle = $toggle }
    $row++
  }
  $foot = New-Object Windows.Forms.FlowLayoutPanel
  $foot.AutoSize = $true; $foot.Margin = New-Pad 0 10 0 0
  $foot.Controls.Add((New-Button 'Edit list' $null $onEdit))
  $foot.Controls.Add((New-Button 'Reload list' $null $onReload))
  $hint = New-Object Windows.Forms.Label
  $hint.Text = 'Closing this window keeps the servers running.'; $hint.AutoSize = $true; $hint.ForeColor = $Theme.Muted; $hint.Margin = New-Pad 12 12 4 4
  $foot.Controls.Add($hint)
  $table.Controls.Add($foot, 0, $row); $table.SetColumnSpan($foot, 7)
  $table.RowCount = $row + 1
  $table.ResumeLayout()
}

function Update-Panel {
  if (-not $form.Visible) { return }
  foreach ($p in $script:Projects) {
    $w = $script:Rows[$p.name]; if (-not $w) { continue }
    $r = $script:Run[$p.name]
    $w.Status.Text = [char]0x25CF + ' ' + (Get-StatusText $p $r)
    $w.Status.ForeColor = switch ($r.Status) { 'On' { $Theme.GreenText } 'Off' { $Theme.Muted } default { $Theme.Amber } }
    if (Test-IsOn $r) { $w.Toggle.Text = 'Turn off'; $w.Toggle.BackColor = $Theme.Surface; $w.Toggle.FlatAppearance.BorderColor = $Theme.Border }
    else { $w.Toggle.Text = 'Turn on'; $w.Toggle.BackColor = $Theme.Green; $w.Toggle.FlatAppearance.BorderColor = $Theme.Green }
  }
}

function Show-Panel {
  Build-Panel
  $form.Show()
  Update-All
  $wa = [Windows.Forms.Screen]::PrimaryScreen.WorkingArea
  $form.Location = New-Object Drawing.Point ([math]::Max($wa.Left, $wa.Right - $form.Width - 16)), ([math]::Max($wa.Top, $wa.Bottom - $form.Height - 16))
  $form.WindowState = 'Normal'
  $form.Activate()
}

# ---------------------------------------------------------------- tray

function Update-Icon {
  if (-not $script:Tray) { return }
  $on = @($script:Projects | Where-Object { Test-IsOn $script:Run[$_.name] }).Count
  $script:Tray.Icon = if ($on) { $IconOn } else { $IconOff }
  $script:Tray.Text = "Dev servers: $on of $($script:Projects.Count) on"
}

function Set-StartWithWindows([bool]$on) {
  if ($on) {
    $sh = New-Object -ComObject WScript.Shell
    $lnk = $sh.CreateShortcut($StartupLnk)
    $lnk.TargetPath = "$env:WINDIR\System32\wscript.exe"; $lnk.Arguments = "`"$Launcher`""
    $lnk.WorkingDirectory = $PSScriptRoot; $lnk.Description = 'Dev servers tray icon'
    $lnk.Save()
  } elseif (Test-Path $StartupLnk) { Remove-Item -Force $StartupLnk }
}

function Exit-Tray([bool]$stopAll) {
  $script:Quitting = $true
  if ($stopAll) { foreach ($p in $script:Projects) { Stop-Project $p } }
  $timer.Stop()
  $script:Tray.Visible = $false
  $script:Tray.Dispose()
  $form.Close()
  [Windows.Forms.Application]::Exit()
}

function Add-MenuItem($menu, $text, $tag, [scriptblock]$onClick) {
  $it = New-Object Windows.Forms.ToolStripMenuItem $text
  $it.Tag = $tag
  if ($onClick) { $it.add_Click($onClick) } else { $it.Enabled = $false }
  [void]$menu.Items.Add($it)
  $it
}

$menu = New-Object Windows.Forms.ContextMenuStrip
$menu.add_Opening({ param($s, $e) Invoke-Safe {
  Update-All
  $menu.Items.Clear()
  [void](Add-MenuItem $menu 'Click a project to turn it on or off' $null $null)
  foreach ($p in $script:Projects) {
    $r = $script:Run[$p.name]
    $it = Add-MenuItem $menu "$($p.name)  -  $(Get-StatusText $p $r)" $p.name { param($s2, $e2) Invoke-Safe { Switch-Project $s2.Tag } }
    $it.Checked = Test-IsOn $r
  }
  [void]$menu.Items.Add((New-Object Windows.Forms.ToolStripSeparator))
  $panel = Add-MenuItem $menu 'Open panel' $null { Invoke-Safe { Show-Panel } }
  $panel.Font = New-Object Drawing.Font($menu.Font, [Drawing.FontStyle]::Bold)
  $sw = Add-MenuItem $menu 'Start with Windows' $null { Invoke-Safe { Set-StartWithWindows (-not (Test-Path $StartupLnk)) } }
  $sw.Checked = Test-Path $StartupLnk
  [void](Add-MenuItem $menu 'Edit project list' $null $onEdit)
  [void]$menu.Items.Add((New-Object Windows.Forms.ToolStripSeparator))
  [void](Add-MenuItem $menu 'Quit, leave servers on' $null { Exit-Tray $false })
  [void](Add-MenuItem $menu 'Quit and turn servers off' $null { Exit-Tray $true })
  $e.Cancel = $false
} })

$script:Tray = New-Object Windows.Forms.NotifyIcon
$script:Tray.Icon = $IconOff
$script:Tray.Text = 'Dev servers'
$script:Tray.ContextMenuStrip = $menu
$script:Tray.add_MouseClick({ param($s, $e) if ($e.Button -eq [Windows.Forms.MouseButtons]::Left) { Invoke-Safe { Show-Panel } } })
$script:Tray.Visible = $true

# ---------------------------------------------------------------- go

Read-Projects
Read-State
foreach ($p in $script:Projects) { if ($script:Run[$p.name].AutoStart -and -not (Test-Ours $script:Run[$p.name])) { Start-Project $p } }

$timer = New-Object Windows.Forms.Timer
$timer.Interval = 3000
$timer.add_Tick({ Invoke-Safe { Update-All } })
$timer.Start()
Update-All

[Windows.Forms.Application]::Run()
$mutex.ReleaseMutex()
