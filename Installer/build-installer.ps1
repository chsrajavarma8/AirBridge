<#
  Builds the Windows release files in Installer\Output:
    AirBridge-Setup.exe                      installer (Start menu, optional desktop icon, firewall rule, uninstaller)
    AirBridge-<version>-win-x64-portable.zip the same app without installing
    checksums.txt                            SHA-256 of both

  Optional code signing (never commit a certificate): set either
    AIRBRIDGE_SIGN_PFX (+ AIRBRIDGE_SIGN_PASSWORD)  path to a .pfx file, or
    AIRBRIDGE_SIGN_THUMBPRINT                       a certificate in the current user's store,
  and make sure signtool.exe (Windows SDK) is installed. Without them the files are unsigned and
  Windows SmartScreen may say "Windows protected your PC" until the download builds reputation.

  1. Builds the iPhone web app (AirBridge.Mobile -> dist), which is bundled into the app as wwwroot.
  2. Publishes AirBridge.Desktop self-contained for win-x64 (.NET and Windows App SDK runtimes included;
     nothing else needs to be installed on the target PC, and Node.js is not needed at run time).
  3. Compiles AirBridge.iss with Inno Setup (ISCC.exe). If Inno Setup is not installed, the compiler
     is fetched once from the Tools.InnoSetup NuGet package into Installer\.tools.

  Usage:  powershell -ExecutionPolicy Bypass -File Installer\build-installer.ps1 [-SkipMobile]
#>
param([switch]$SkipMobile)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$publish = Join-Path $root "artifacts\publish"

function Invoke-Step([string]$what, [scriptblock]$cmd) {
  Write-Host "==> $what" -ForegroundColor Cyan
  & $cmd
  if ($LASTEXITCODE -ne 0) { throw "$what failed (exit code $LASTEXITCODE)" }
}

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
  $local = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
  if (Test-Path $local) { $dotnet = Get-Item $local } else { throw ".NET 10 SDK not found (https://dot.net)" }
}
$dotnetPath = if ($dotnet -is [System.Management.Automation.CommandInfo]) { $dotnet.Source } else { $dotnet.FullName }

if (-not $SkipMobile) {
  Push-Location (Join-Path $root "AirBridge.Mobile")
  try {
    if (-not (Test-Path node_modules)) { Invoke-Step "npm ci (iPhone web app)" { npm ci --no-audit --no-fund } }
    Invoke-Step "npm run build (iPhone web app)" { npm run build }
  } finally { Pop-Location }
}
if (-not (Test-Path (Join-Path $root "AirBridge.Mobile\dist\index.html"))) { throw "AirBridge.Mobile\dist is missing - build the iPhone web app first" }

[xml]$props = Get-Content (Join-Path $root "Directory.Build.props")
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version

if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
Invoke-Step "dotnet publish AirBridge.Desktop $version (Release, win-x64, self-contained)" {
  & $dotnetPath publish (Join-Path $root "AirBridge.Desktop\AirBridge.Desktop.csproj") -c Release -r win-x64 --self-contained true -p:Platform=x64 -o $publish -v minimal
}
foreach ($f in "AirBridge.exe", "wwwroot\index.html", "Legal\privacy.md", "Resources\Strings\te.json") {
  if (-not (Test-Path (Join-Path $publish $f))) { throw "Published output is missing $f" }
}

# ---- optional signing
$signArgs = $null
if ($env:AIRBRIDGE_SIGN_PFX -or $env:AIRBRIDGE_SIGN_THUMBPRINT) {
  $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1
  if (-not $signtool) { throw "Signing requested but signtool.exe (Windows SDK) was not found" }
  $id = if ($env:AIRBRIDGE_SIGN_PFX) {
    $pw = if ($env:AIRBRIDGE_SIGN_PASSWORD) { " /p `"$($env:AIRBRIDGE_SIGN_PASSWORD)`"" } else { "" }
    "/f `"$($env:AIRBRIDGE_SIGN_PFX)`"$pw"
  } else { "/sha1 $($env:AIRBRIDGE_SIGN_THUMBPRINT)" }
  $signArgs = "`"$($signtool.FullName)`" sign $id /fd SHA256 /td SHA256 /tr http://timestamp.digicert.com /d AirBridge"
  Invoke-Step "Sign AirBridge.exe" { cmd /c "$signArgs `"$(Join-Path $publish 'AirBridge.exe')`"" }
}

$iscc = @(
  (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
  (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
  (Join-Path $PSScriptRoot ".tools\innosetup\tools\ISCC.exe")
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
  Write-Host "==> Fetching Inno Setup compiler (Tools.InnoSetup 6.7.3 from nuget.org)" -ForegroundColor Cyan
  $tools = Join-Path $PSScriptRoot ".tools"
  New-Item -ItemType Directory -Force $tools | Out-Null
  $pkg = Join-Path $tools "innosetup.nupkg"
  Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/tools.innosetup/6.7.3/tools.innosetup.6.7.3.nupkg" -OutFile $pkg -UseBasicParsing
  Add-Type -AssemblyName System.IO.Compression.FileSystem
  [System.IO.Compression.ZipFile]::ExtractToDirectory($pkg, (Join-Path $tools "innosetup"))
  $iscc = Join-Path $tools "innosetup\tools\ISCC.exe"
}

$isccArgs = @("/DAppVersion=$version", "/DPublishDir=$publish")
if ($signArgs) { $isccArgs += @("/DSign", "/Sabsign=$signArgs `$f") }
Invoke-Step "Compile installer" { & $iscc @isccArgs (Join-Path $PSScriptRoot "AirBridge.iss") }
$outDir = Join-Path $PSScriptRoot "Output"
$out = Join-Path $outDir "AirBridge-Setup.exe"

$portable = Join-Path $outDir "AirBridge-$version-win-x64-portable.zip"
if (Test-Path $portable) { Remove-Item $portable -Force }
Write-Host "==> Portable zip" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $publish "*") -DestinationPath $portable -CompressionLevel Optimal

$lines = foreach ($f in $out, $portable) { "{0}  {1}" -f (Get-FileHash $f -Algorithm SHA256).Hash.ToLowerInvariant(), (Split-Path $f -Leaf) }
Set-Content -Path (Join-Path $outDir "checksums.txt") -Value $lines -Encoding ascii
Write-Host ("Done: {0} ({1:N1} MB), {2} ({3:N1} MB), checksums.txt" -f $out, ((Get-Item $out).Length / 1MB), $portable, ((Get-Item $portable).Length / 1MB)) -ForegroundColor Green
