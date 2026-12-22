#requires -Version 7.0
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    if (!(Test-Path -LiteralPath '.lab/jellyfin/MediaBrowser.Controller.dll') -or
        !(Test-Path -LiteralPath '.lab/jellyfin/e_sqlite3.dll')) {
        throw 'Extract the Jellyfin Server 12.4 Windows binaries to .lab/jellyfin first.'
    }
    dotnet build Lift.csproj -c Release --nologo
    if ($LASTEXITCODE) { throw 'Plugin build failed' }
    dotnet run --project tests/ApiIsolation/Check.csproj -- bin/Release/net10.0/Jellyfin.Plugin.Lift.dll
    if ($LASTEXITCODE) { throw 'Jellyfin API isolation check failed' }
    dotnet run --project tests/SyncTests.csproj
    if ($LASTEXITCODE) { throw 'Sync tests failed' }
    node tests/dashboard.cjs
    if ($LASTEXITCODE) { throw 'Dashboard tests failed' }

    node tests/downloads.cjs
    if ($LASTEXITCODE) { throw 'Downloads tests failed' }
    $version = ([xml](Get-Content Lift.csproj -Raw)).Project.PropertyGroup.Version
    $output = "bin/Lift-$version.zip"
    Compress-Archive -LiteralPath 'bin/Release/net10.0/Jellyfin.Plugin.Lift.dll' -DestinationPath $output -Force
    Get-FileHash -LiteralPath $output -Algorithm SHA256
}
finally {
    Pop-Location
}
