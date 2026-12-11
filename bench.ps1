# VeriCopy ベンチマーク
#   各ツールごとに新しいテストデータを非バッファ書き込みで生成 (コールドキャッシュ) してから計測。
#   バッファ書き込みのツールは「コマンド終了時点」ではデータがまだメモリ上にあるため、
#   続けて全ファイルを FlushFileBuffers するまでの時間 (=実際にディスクへ書き終わるまで) も計測する。
param(
    [string]$WorkDir = "$env:TEMP\vcopy-bench",
    [string]$DstDir = "",          # 省略時は WorkDir\dst (同一ドライブ)
    [string[]]$Only = @(),         # 実行するツール名の部分一致フィルタ
    [ValidateSet("large", "small")][string]$Set = "large",
    [int]$LargeCount = 2, [int]$LargeMB = 2048,
    [int]$SmallCount = 20000, [int]$SmallMaxKB = 128
)
$ErrorActionPreference = "Stop"
$vc = "$PSScriptRoot\src\Cli\bin\Release\net10.0-windows\vcopy.exe"
$bt = "$PSScriptRoot\tools\BenchTool\bin\Release\net10.0-windows\BenchTool.exe"

$tools = [ordered]@{
    "vcopy (検証+フラッシュ)" = { param($s, $d) & $vc "$s\*" $d -q | Out-Null }
    "vcopy --no-verify"      = { param($s, $d) & $vc "$s\*" $d -q --no-verify | Out-Null }
    "robocopy /E"            = { param($s, $d) robocopy $s $d /E /R:0 /NFL /NDL /NJH /NJS /NP | Out-Null }
    "robocopy /E /MT:16"     = { param($s, $d) robocopy $s $d /E /R:0 /MT:16 /NFL /NDL /NJH /NJS /NP | Out-Null }
    "robocopy /E /J"         = { param($s, $d) robocopy $s $d /E /R:0 /J /NFL /NDL /NJH /NJS /NP | Out-Null }
    "Copy-Item (CopyFileEx)" = { param($s, $d) New-Item -ItemType Directory $d | Out-Null; Copy-Item "$s\*" $d -Recurse }
}

New-Item -ItemType Directory -Force $WorkDir | Out-Null
$src = Join-Path $WorkDir "src"
$dst = if ($DstDir) { New-Item -ItemType Directory -Force $DstDir | Out-Null; Join-Path $DstDir "dst" } else { Join-Path $WorkDir "dst" }
"{0,-24} {1,9} {2,12} {3,12}" -f "ツール", "コピー", "+フラッシュ", "実効速度"
foreach ($name in $tools.Keys) {
    if ($Only.Count -gt 0 -and -not ($Only | Where-Object { $name -like "*$_*" })) { continue }
    foreach ($p in $src, $dst) { if (Test-Path $p) { Remove-Item -Recurse -Force $p } }
    if ($Set -eq "large") { & $bt gen $src $LargeCount $LargeMB 0 1 | Out-Null }
    else { & $bt gen $src 0 1 $SmallCount $SmallMaxKB | Out-Null }
    $bytes = (Get-ChildItem $src -Recurse -File | Measure-Object Length -Sum).Sum

    $sw = [Diagnostics.Stopwatch]::StartNew()
    & $tools[$name] $src $dst
    $copy = $sw.Elapsed.TotalSeconds
    & $bt flush $dst
    $total = $sw.Elapsed.TotalSeconds

    "{0,-24} {1,8:F2}s {2,11:F2}s {3,9:F0} MB/s" -f $name, $copy, $total, ($bytes / 1MB / $total)
}
foreach ($p in $src, $dst) { if (Test-Path $p) { Remove-Item -Recurse -Force $p } }
