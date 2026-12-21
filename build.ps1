# Builds 11ports from src. Needs the .NET 10 SDK.
#   build.ps1              app\11ports.exe, for this PC
#   build.ps1 -Standalone  dist\11ports-x64.exe and dist\11ports-arm64.exe: one file each, for PCs without .NET
param([switch]$Standalone)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src\11ports.csproj'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { Write-Host 'This needs the .NET 10 SDK: https://dotnet.microsoft.com/download'; exit 1 }

if ($Standalone) {
  $dist = Join-Path $PSScriptRoot 'dist'
  foreach ($arch in 'x64', 'arm64') {
    $out = Join-Path $PSScriptRoot "src\obj\standalone-$arch"
    dotnet publish $project -c Release -r "win-$arch" --self-contained -o $out --nologo -v q -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    New-Item -ItemType Directory -Force $dist | Out-Null
    Copy-Item -Force (Join-Path $out '11ports.exe') (Join-Path $dist "11ports-$arch.exe")
    Write-Host "Built $dist\11ports-$arch.exe"
  }
  exit 0
}

$app = Join-Path $PSScriptRoot 'app'
if (Get-Process 11ports -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$app\*" }) {
  Write-Host '11ports is running. Right-click its dot by the clock, choose "Quit, leave servers on", and run this again.'; exit 1
}
dotnet publish $project -c Release -o $app --nologo -v q
if ($LASTEXITCODE) { exit $LASTEXITCODE }
Write-Host "Built $app\11ports.exe"
