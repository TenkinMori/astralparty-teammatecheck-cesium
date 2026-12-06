$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$ver = '1.2.4'

dotnet build "$root\src\TeammateCheckMod" -c Release -v q --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet build 失败" }

$out = Join-Path $root 'dist\TeammateCheckMod'
New-Item -ItemType Directory -Force $out | Out-Null
Copy-Item "$root\src\TeammateCheckMod\bin\Release\netstandard2.0\TeammateCheckMod.dll" $out -Force
Copy-Item "$root\src\TeammateCheckMod\TeammateCheckMod.json" $out -Force
if (Test-Path "$root\icon.png") { Copy-Item "$root\icon.png" $out -Force }

$zip = Join-Path $root "dist\TeammateCheckMod-$ver.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
$pack = Join-Path $root 'dist\_pack'
if (Test-Path $pack) { Remove-Item $pack -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $pack 'TeammateCheckMod') | Out-Null
Copy-Item "$out\*" (Join-Path $pack 'TeammateCheckMod') -Force
Compress-Archive -Path (Join-Path $pack 'TeammateCheckMod') -DestinationPath $zip
Remove-Item $pack -Recurse -Force

Write-Host "OK -> $out"
Get-ChildItem $out | Select-Object Name, Length | Format-Table -AutoSize
Get-Item $zip | Select-Object Name, Length | Format-Table -AutoSize
