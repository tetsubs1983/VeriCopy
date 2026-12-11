# dist\VeriCopy.exe / dist\vcopy.exe からインストーラー (dist\VeriCopy-<ver>-Setup.exe) を作る。
# 先に単体 EXE を発行しておくこと。Inno Setup 6 が必要 (https://jrsoftware.org/isinfo.php)。
$ErrorActionPreference = 'Stop'
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) が見つかりません。' }
foreach ($f in 'VeriCopy.exe', 'vcopy.exe') {
    if (-not (Test-Path "$PSScriptRoot\..\dist\$f")) { throw "dist\$f がありません。先に発行してください。" }
}
& $iscc /Q "$PSScriptRoot\VeriCopy.iss"
if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)" }
Get-ChildItem "$PSScriptRoot\..\dist\VeriCopy-*-Setup.exe" | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
