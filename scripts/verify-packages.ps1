#Requires -Version 7.2
param(
    [string]$Source = 'https://api.nuget.org/v3/index.json',
    [switch]$Published
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -Raw "$root/Directory.Build.props")).Project.PropertyGroup.Version
if ($version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z') { throw 'Invalid version.' }
$commit = git -C $root rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'A git checkout is required.' }
# Keep package boundaries intentional. No provider, storage, transport SDK or web framework in the primary SDK.
$dependencies = [ordered]@{
    'Mofta7.Core' = @()
    'Mofta7' = @('Mofta7.Core', 'Microsoft.Extensions.DependencyInjection.Abstractions')
    'Mofta7.Entra' = @('Mofta7.Core', 'Azure.Core', 'Azure.Identity')
    'Mofta7.OAuth' = @('Mofta7.Core', 'Duende.IdentityModel')
    'Mofta7.Sqlite' = @('Mofta7', 'Microsoft.Data.Sqlite')
    'Mofta7.AspNetCore' = @('Mofta7', 'Microsoft.AspNetCore.App')
    'Mofta7.Mcp' = @('Mofta7', 'ModelContextProtocol.Core')
}
$ids = @($dependencies.Keys)
$packages = Join-Path $root "artifacts/packages/$version"
$scratch = Join-Path $root ('artifacts/smoke/' + [Guid]::NewGuid().ToString('N'))

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed." }
}

function Check-Package([string]$path, [string]$id) {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry("$id.nuspec").Open())
        try { $metadata = ([xml]$reader.ReadToEnd()).package.metadata } finally { $reader.Dispose() }
        if ($metadata.id -cne $id -or $metadata.version -cne $version -or $metadata.repository.commit -cne $commit -or
            $metadata.repository.url -cne 'https://github.com/MoaidHathot/Mofta7' -or $metadata.license.'#text' -cne 'MIT') {
            throw "Unexpected identity or source metadata in $path."
        }
        foreach ($dependency in $metadata.dependencies.group.dependency) {
            if ($dependency.id -like 'Mofta7*' -and ($dependency.id -cnotin $ids -or $dependency.version -cne $version)) {
                throw "Unexpected project reference in $path."
            }
        }
        $actual = @($metadata.dependencies.group.dependency.id) + @($metadata.frameworkReferences.group.frameworkReference.name)
        $actual = @($actual | Where-Object { $_ } | Sort-Object)
        if (($actual -join ',') -cne (($dependencies[$id] | Sort-Object) -join ',')) {
            throw "Unexpected package boundary for ${id}: $actual"
        }
        $dll = "lib/net10.0/$id.dll"
        if (!$zip.GetEntry($dll) -or !$zip.GetEntry('README.md') -or !$zip.GetEntry("lib/net10.0/$id.xml") -or
            @($zip.Entries | Where-Object { $_.FullName -match '\.(dll|exe|pfx|db|pem|account\.json)$' -and $_.FullName -cne $dll }).Count) {
            throw "Unexpected package contents: $path."
        }
        $stream = $zip.GetEntry($dll).Open()
        try { $packedHash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
        if ($Published) {
            # NuGet.org repository-signs the archive. Compare its assembly against the original release artifact.
            $candidate = [IO.Compression.ZipFile]::OpenRead("$packages/$id.$version.nupkg")
            try {
                $stream = $candidate.GetEntry($dll).Open()
                try { $expectedHash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
            } finally { $candidate.Dispose() }
        } else { $expectedHash = (Get-FileHash "$root/src/$id/bin/Release/net10.0/$id.dll").Hash }
        if ($packedHash -ne $expectedHash) { throw "Binary mismatch: $id" }
        Write-Host "Verified $id $version"
    } finally { $zip.Dispose() }
}

function Test-Upgrade {
    # Independently restore the published 0.2 host and seed a real database. Only the consumer
    # binary and its data cross this boundary; the new host gets no old SDK implementations.
    $legacy = "$scratch/legacy"
    $app = "$scratch/upgrade"
    Copy-Item "$root/tests/Upgrade/Legacy" $legacy -Recurse -Exclude bin,obj
    Copy-Item "$root/tests/Upgrade/Host" $app -Recurse -Exclude bin,obj
    $baseline = @('--source', $Source)
    $candidate = $env:MOFTA7_CANDIDATES
    try {
        if (!$Published -and $env:MOFTA7_BASELINE) {
            $env:MOFTA7_CANDIDATES = $env:MOFTA7_BASELINE
            $baseline = @('--configfile', "$scratch/combined/NuGet.local.config")
        }
        Invoke-Dotnet restore "$legacy/LegacyConsumer.csproj" @baseline --packages "$scratch/legacy-cache" --verbosity quiet
    } finally { $env:MOFTA7_CANDIDATES = $candidate }
    Invoke-Dotnet build "$legacy/LegacyConsumer.csproj" -c Release --no-restore --verbosity quiet
    $old = "$legacy/bin/Release/net10.0"
    $hashes = @{
        Core = 'CA8AD4A01C5F75E4B6F74481BED17F4B21D751122346616C9D8931CDBAF45400'
        Http = '0C8D917D804E9A946434BA322F46EB8A51E53F7AACE520AB4C43BC9FAE1D6DC0'
        Policies = '68B809BDA1FF2BF4685807B31210074E6F119F3CD2974BD1BE63AE3E0CD96D64'
        Coordination = '1825F4EB6EA6F75AC89672CD6301CE7C604F275C646DDA9DC12A64649C7FD4C8'
        Inbox = 'D3884505960C093CC7161411F7570AF76FAB9AFD727BE3278CAF38D5D6471224'
        Sqlite = 'FB9E6B69667F9DC2AABC244E9689135A166E558E9C16DEF8464BD013B83F349B'
    }
    foreach ($name in $hashes.Keys) {
        if ((Get-FileHash "$old/Mofta7.$name.dll").Hash -cne $hashes[$name]) { throw "Unexpected 0.2.0 baseline: $name" }
    }
    Invoke-Dotnet "$old/LegacyConsumer.dll" "$scratch/data"

    $bundle = "$packages/Mofta7.Forwarders.$version.zip"
    if (!$Published) {
        $null = New-Item -ItemType Directory "$scratch/forwarders"
        foreach ($name in 'Mofta7.Http','Mofta7.Policies','Mofta7.Coordination','Mofta7.Inbox') {
            $dir = "$scratch/build-$name"
            $null = New-Item -ItemType Directory $dir
            Copy-Item "$root/compat/Forwarder.csproj","$root/compat/$name.cs" $dir
            Invoke-Dotnet restore "$dir/Forwarder.csproj" @restore "-p:LegacyName=$name" --verbosity quiet
            Invoke-Dotnet build "$dir/Forwarder.csproj" -c Release --no-restore "-p:LegacyName=$name" "-p:Mofta7Version=$version" --verbosity quiet
            Copy-Item "$dir/bin/Release/net10.0/$name.dll" "$scratch/forwarders"
        }
        Copy-Item "$root/LICENSE","$root/docs/upgrading.md" "$scratch/forwarders"
        [IO.Compression.ZipFile]::CreateFromDirectory("$scratch/forwarders", "$scratch/forwarders.zip")
        Move-Item "$scratch/forwarders.zip" $bundle -Force
    }
    # Exercise the exact archive attached to the release, also in the post-publish check.
    [IO.Compression.ZipFile]::ExtractToDirectory($bundle, "$app/plugins")
    Copy-Item "$old/LegacyConsumer.dll" "$app/plugins"
    Invoke-Dotnet restore "$app/UpgradeHost.csproj" @restore --verbosity quiet
    Invoke-Dotnet run --project "$app/UpgradeHost.csproj" -c Release --no-restore "-p:Mofta7Version=$version" -- "$scratch/data"
}

if (!$Published) {
    $projects = @(Get-ChildItem "$root/src/*/*.csproj")
    if (Compare-Object $ids $projects.BaseName -CaseSensitive) { throw 'Update the release package allowlist.' }
    foreach ($id in $ids) {
        Invoke-Dotnet pack "$root/src/$id/$id.csproj" --configuration Release --no-build -o $packages
        Check-Package "$packages/$id.$version.nupkg" $id
    }
    if (@(Get-ChildItem "$packages/*.nupkg").Count -ne $ids.Count) { throw 'Unexpected package files.' }
}

# Compile in an empty project with an isolated global-packages directory. Source mapping binds every Mofta7 dependency to the candidate feed.
$oldCandidates = $env:MOFTA7_CANDIDATES
$oldUpstream = $env:MOFTA7_UPSTREAM
try {
    $null = New-Item -ItemType Directory "$scratch/combined" -Force
    Copy-Item "$root/tests/PackageConsumer/*" -Destination "$scratch/combined" -Exclude bin,obj
    $project = "$scratch/combined/PackageConsumer.csproj"
    $restore = @('--packages', "$scratch/cache", '--no-http-cache', "-p:Mofta7Version=$version")
    if ($Published) { $restore += @('--source', $Source) }
    else {
        $env:MOFTA7_CANDIDATES = $packages
        $env:MOFTA7_UPSTREAM = $Source
        $restore += @('--configfile', "$scratch/combined/NuGet.local.config")
    }
    if ($Published) {
        # Publication succeeds before NuGet indexing and validation finish. Allow up to 12 minutes for registration.
        $deadline = [DateTimeOffset]::UtcNow.AddMinutes(12)
        do {
            & dotnet restore $project @restore --verbosity quiet
            if ($LASTEXITCODE -eq 0) { break }
            if ([DateTimeOffset]::UtcNow -ge $deadline) { throw 'NuGet.org restore failed after registration window.' }
            Write-Host 'Waiting for NuGet.org registration before retrying the public restore.'
            Start-Sleep -Seconds 25
        } while ($true)
    } else { Invoke-Dotnet restore $project @restore }
    foreach ($id in $ids) {
        $lower = $id.ToLowerInvariant()
        $file = "$scratch/cache/$lower/$version/$lower.$version.nupkg"
        if ($Published) { Check-Package $file $id }
        elseif ((Get-FileHash $file).Hash -ne (Get-FileHash "$packages/$id.$version.nupkg").Hash) { throw "Restored the wrong package: $id" }
    }
    Invoke-Dotnet run --project $project --no-restore --configuration Release "-p:Mofta7Version=$version"

    foreach ($id in $ids) {
        $folder = New-Item -ItemType Directory "$scratch/$id"
        Copy-Item "$root/tests/StandaloneConsumer/*" -Destination $folder.FullName -Exclude bin,obj
        $project = "$folder/StandaloneConsumer.csproj"
        $feature = if ($id -eq 'Mofta7') { 'Sdk' } else { $id.Split('.')[-1] }
        $props = @("-p:Install=$id", "-p:Feature=$feature", "-p:Mofta7Version=$version")
        Invoke-Dotnet restore $project @restore "-p:Install=$id" "-p:Feature=$feature" --verbosity quiet
        $assets = Get-Content -Raw "$folder/obj/project.assets.json" | ConvertFrom-Json -AsHashtable
        $expected = @($id)
        if ($id -ne 'Mofta7.Core') { $expected += 'Mofta7.Core' }
        if ($dependencies[$id] -contains 'Mofta7') { $expected += 'Mofta7' }
        $resolved = @($assets.libraries.Keys | Where-Object { $_ -like 'Mofta7*' })
        if (Compare-Object @($expected | ForEach-Object { "$_/$version" }) $resolved -CaseSensitive) {
            throw "Unexpected standalone package graph for ${id}: $resolved"
        }
        Invoke-Dotnet run --project $project --no-restore --configuration Release @props
        Write-Host "Standalone install passed: $id"
    }
    Test-Upgrade
} finally {
    $env:MOFTA7_CANDIDATES = $oldCandidates
    $env:MOFTA7_UPSTREAM = $oldUpstream
    if (Test-Path $scratch) { Remove-Item $scratch -Recurse -Force }
}
