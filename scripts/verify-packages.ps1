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
$ids = @('Mofta7.Core', 'Mofta7.Entra', 'Mofta7.OAuth', 'Mofta7.Http', 'Mofta7.Policies', 'Mofta7.Coordination',
         'Mofta7.Inbox', 'Mofta7.Sqlite', 'Mofta7.AspNetCore', 'Mofta7.Mcp', 'Mofta7')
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
        if ($id -ceq 'Mofta7.Core' -and $metadata.dependencies.group.dependency) { throw 'Core must remain dependency-free.' }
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
    $null = New-Item -ItemType Directory $scratch
    Copy-Item "$root/tests/PackageConsumer/*" -Destination $scratch -Exclude bin,obj
    $project = "$scratch/PackageConsumer.csproj"
    $restore = @('--packages', "$scratch/cache", '--no-http-cache', "-p:Mofta7Version=$version")
    if ($Published) { $restore += @('--source', $Source) }
    else {
        $env:MOFTA7_CANDIDATES = $packages
        $env:MOFTA7_UPSTREAM = $Source
        $restore += @('--configfile', "$scratch/NuGet.local.config")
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
} finally {
    $env:MOFTA7_CANDIDATES = $oldCandidates
    $env:MOFTA7_UPSTREAM = $oldUpstream
    if (Test-Path $scratch) { Remove-Item $scratch -Recurse -Force }
}
