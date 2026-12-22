param(
    [string]$Dotnet = "dotnet",
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "..\body\terraria-bot.csproj"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
Write-Host "[terra-commander] building protocol body with $Dotnet ($Configuration) ..."
& $Dotnet build $project -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$dll = Join-Path $PSScriptRoot "..\body\bin\$Configuration\net9.0\terraria-bot.dll"
Write-Host "[terra-commander] built: $dll"
