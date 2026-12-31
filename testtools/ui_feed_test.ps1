# 「把文件拖到主窗口」的程序接口级测试。
#
# 背景：主窗口是 AllowsTransparency 的透明窗，合成拖拽进不去；跨进程调窗口上的
# IDropTarget 也拿不到（指针只在目标进程有效）。所以产品里留了一个 Debug-only
# 的注入开关 --feed，走的正是投放之后的 EnqueueFiles 路径。
#
# 这个脚本负责：启动 GUI → 用 --feed 注入样本目录 → 用 UIA 确认主窗口确实开始
# 处理并回报进度 → 关闭。Release 构建没有 --feed，脚本会明确报错退出。
param(
  [string]$exe,
  [int]$TimeoutSeconds = 60
)
$ErrorActionPreference = 'Stop'
function Unverified($msg) { Write-Host "UNVERIFIED|未覆盖：$msg"; exit 2 }
function Test-FeedOwnership($expected, $observed, $owner, $parent, $notBefore, $started) {
  return ($observed -and $expected -ieq $observed -and $owner -gt 0 -and $owner -eq $parent -and
          $notBefore -is [datetime] -and $started -is [datetime] -and $started -ge $notBefore)
}
$repo = Split-Path -Parent $PSScriptRoot
if (-not $exe) { $exe = Join-Path $repo 'Auto7z_WPF\Auto7z_WPF\bin\Debug\Auto7zGUI.exe' }
$exe = [IO.Path]::GetFullPath($exe)
if (-not [IO.File]::Exists($exe) -or (Split-Path -Leaf (Split-Path -Parent $exe)) -ine 'Debug' -or
    (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $exe) '.config'))) {
  Unverified '缺少非便携 Debug GUI；Release 不支持 --feed'
}
$conflicts = @(Get-Process Auto7zGUI, Auto7z, Auto7zWatchdog, 7z -ErrorAction SilentlyContinue)
if ($conflicts.Count -gt 0) { Unverified '已有产品或 7z 进程，拒绝接管' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
if ($env:TEMP -notmatch '^[a-zA-Z]:\\' -or -not [IO.Directory]::Exists($env:TEMP)) { Unverified '缺少本地临时根' }
$work = Join-Path $env:TEMP ('Auto7zTest_feedrun-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $work) { Unverified '工作目录已存在' }
$src = Join-Path $work 'payload'
[IO.Directory]::CreateDirectory($src) | Out-Null
$dataRoot = Join-Path $work 'data'
[IO.Directory]::CreateDirectory($dataRoot) | Out-Null
$expectedSevenZip = Join-Path $dataRoot 'Auto7z\7-Zip\7z.exe'
function Start-FeedProcess([string]$arguments) {
  $info = New-Object System.Diagnostics.ProcessStartInfo
  $info.FileName = $exe
  $info.Arguments = $arguments
  $info.UseShellExecute = $false
  $info.CreateNoWindow = $true
  $info.EnvironmentVariables['AUTO7Z_DATA_ROOT'] = $dataRoot
  $info.EnvironmentVariables['AUTO7Z_NO_WATCHDOG'] = '1'
  return [Diagnostics.Process]::Start($info)
}
$rnd = New-Object byte[] (24MB)
(New-Object System.Random 31).NextBytes($rnd)
1..2 | ForEach-Object { [IO.File]::WriteAllBytes((Join-Path $src "part$_.bin"), $rnd) }

function Fail($msg) { Write-Host "[失败] $msg" -ForegroundColor Red; exit 1 }
function Ok($msg) { Write-Host "[通过] $msg" -ForegroundColor Green }

$proc = Start-FeedProcess ''
Start-Sleep -Seconds 3
if ($proc.HasExited) { Fail '主程序启动即退出' }
try {
  $mainImage = [IO.Path]::GetFullPath($proc.MainModule.FileName)
} catch {
  Unverified '无法读取主进程实际映像'
}
if ($mainImage -ine $exe) { Unverified "主进程映像归属不符：$mainImage != $exe" }
$mainPid = $proc.Id

$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition -ArgumentList ([System.Windows.Automation.AutomationElement]::NameProperty), "Auto7z"
$win = $null
for ($i = 0; $i -lt 40; $i++) {
  if (-not $cond) { break }
  $win = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
  if ($win) { break }
  Start-Sleep -Milliseconds 250
}
if (-not $win) { Fail '主窗口没出现' }
if ($win.Current.ProcessId -ne $mainPid) {
  Unverified "主窗口不属于本轮主进程：窗口 PID=$($win.Current.ProcessId)，主 PID=$mainPid"
}
Ok "主窗口已就绪：[$($win.Current.Name)]（PID=$mainPid）"

# 注入（第二个实例把路径交给已在运行的实例，与用户拖拽后的处理同一条路径）
$notBefore = [DateTime]::UtcNow
$feed = Start-FeedProcess ('--feed "' + $src + '"')
try { $feedImage = [IO.Path]::GetFullPath($feed.MainModule.FileName) } catch { $feedImage = '' }
if (-not $feed.WaitForExit(15000)) { Unverified '注入实例超时；未核实交接' }
if ($feedImage -ine $exe) { Unverified '无法核实发送方实际映像，不能使用 StartInfo 代替' }
if ($feed.ExitCode -ne 0) { Fail "注入实例退出码=$($feed.ExitCode)" }
Ok '发送方已退出，退出码 0；仍需独立确认接收方任务'
# 等任务真的起来
$saw7z = $false
$sevenZipRuns = @{}
$progressTexts = New-Object System.Collections.Generic.HashSet[string]
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ((Get-Date) -lt $deadline) {
  if (-not $saw7z) {
    foreach ($z in @(Get-Process 7z -ErrorAction SilentlyContinue)) {
      try {
        $image = [IO.Path]::GetFullPath($z.MainModule.FileName)
        $started = $z.StartTime.ToUniversalTime()
        $child = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$($z.Id)" -ErrorAction Stop
        if ($proc.HasExited -or $z.HasExited -or $win.Current.ProcessId -ne $mainPid -or
            $child.ExecutablePath -ine $image -or
            -not (Test-FeedOwnership $expectedSevenZip $image $mainPid $child.ParentProcessId $notBefore $started)) {
          Unverified '7z 非本轮接收方的子进程，或映像/启动时间不符'
        }
        $sevenZipRuns[$z.Id] = @{ Process = $z; Image = $image; Started = $started }
      } catch { Unverified '无法读取并核实 7z 映像、父进程和启动时间' }
    }
    $saw7z = $sevenZipRuns.Count -gt 0
  }
  $all = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
  foreach ($e in $all) {
    if ($e.Current.ControlType.ProgrammaticName -eq 'ControlType.Text') {
      $n = $e.Current.Name
      if ($n -match '7z|MD5|%') { [void]$progressTexts.Add($n) }
      if ($n -match '完成|失败') { $deadline = (Get-Date) }
    }
  }
  if (-not $saw7z -and ((Get-Date) -gt $deadline)) { break }
  Start-Sleep -Milliseconds 250
}

if ($saw7z) { Ok '注入后确实起了 7z 子进程（任务真的跑了）' } else { Unverified '不能证实接收方启动了本轮 7z' }
if ($progressTexts.Count -ge 3) {
  Ok "主窗口进度文本变化 $($progressTexts.Count) 种（例如：$(($progressTexts | Select-Object -First 1))）"
} elseif ($progressTexts.Count -ge 1) {
  Ok "主窗口有进度文本，但只采到 $($progressTexts.Count) 种（任务太快）"
} else {
  Fail '主窗口没有出现任何进度文本'
}

$proc.CloseMainWindow() | Out-Null
$proc.WaitForExit(10000) | Out-Null
$left = @()
foreach ($entry in $sevenZipRuns.Values) {
  $child = $entry.Process
  try {
    if (-not $child.HasExited) { $left += $child.Id }
  } catch { $left += $entry.Process.Id }
}
if ($left.Count -gt 0) {
  Fail "本轮登记的 7z 未退出，保留证据而不强杀：$($left -join ',')"
}
if ($proc.HasExited -eq $false) {
  Fail "主进程未在收尾期限内退出，保留证据：PID=$mainPid"
}
Write-Host "保留本轮取证目录：$work"
Write-Host '全部通过'
exit 0
