#Requires -Version 7.2
param([string]$Source = 'https://api.nuget.org/v3/index.json')
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    dotnet restore Mofta7.slnx --locked-mode --source $Source
    if ($LASTEXITCODE -ne 0) { throw 'Locked restore failed.' }
    dotnet build Mofta7.slnx --configuration Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    dotnet test Mofta7.slnx --configuration Release --no-build --blame-hang-timeout 120s
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    & "$PSScriptRoot/verify-packages.ps1" -Source $Source
} finally { Pop-Location }
