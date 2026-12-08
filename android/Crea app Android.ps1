# Compila l'app Android e copia il file da installare in "download". Servono gli strumenti in
# %LOCALAPPDATA%\IU4QRW-AndroidTools (SDK .NET con il carico di lavoro "android", Java e Android SDK).
# (Solo caratteri ASCII, cosi' Windows PowerShell lo legge senza errori.)
$ErrorActionPreference = 'Stop'
$tools = Join-Path $env:LOCALAPPDATA 'IU4QRW-AndroidTools'
$dotnet = Join-Path $tools 'dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { Write-Host "Mancano gli strumenti in $tools"; exit 1 }
$jdk = (Get-ChildItem -LiteralPath (Join-Path $tools 'jdk') -Directory | Select-Object -First 1).FullName
$env:DOTNET_ROOT = Join-Path $tools 'dotnet'
$env:DOTNET_MULTILEVEL_LOOKUP = '0'

$project = Join-Path $PSScriptRoot 'IU4QRW.Remoto.csproj'
& $dotnet build $project -c Release "-p:AndroidSdkDirectory=$(Join-Path $tools 'sdk')" "-p:JavaSdkDirectory=$jdk" -nologo -v q
if ($LASTEXITCODE -ne 0) { exit 1 }

$version = [regex]::Match((Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..\IU4QRW-RadioStationControl.csproj')), '<Version>([\d.]+)</Version>').Groups[1].Value
$apk = Join-Path $PSScriptRoot 'bin\Release\net10.0-android\it.iu4qrw.remoto-Signed.apk'
$download = Join-Path $PSScriptRoot '..\download'
New-Item -ItemType Directory -Force -Path $download | Out-Null
$out = Join-Path $download "IU4QRW-Remoto-$version-Android.apk"
Copy-Item -LiteralPath $apk -Destination $out -Force
Write-Host "Fatto: $([IO.Path]::GetFullPath($out))"
