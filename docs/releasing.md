# Verification and releases

## Verify locally

From a clean checkout with .NET 10, Git and PowerShell 7.2 or later:

```powershell
./scripts/verify.ps1
dotnet format whitespace Mofta7.slnx --no-restore --verify-no-changes
```

`-Source` accepts an approved NuGet v3 mirror. `verify.ps1` restores locked dependencies, builds the solution, runs the two test projects and packs the seven allowlisted projects in `src/`. [PackageConsumer](../tests/PackageConsumer) exercises the combined SDK and [StandaloneConsumer](../tests/StandaloneConsumer) compiles and runs once per top-level package. The checks cover dependency graphs, versions, MIT license, assembly hashes and source commit. Source mapping selects `Mofta7*` from `artifacts/packages/<version>/` with a fresh package cache.

The [upgrade check](../tests/Upgrade) separately restores the released 0.2.0 baseline and verifies its DLL hashes. If a mirror lacks 0.2.0, set `MOFTA7_BASELINE` to a local folder containing the [v0.2.0 release packages](https://github.com/MoaidHathot/Mofta7/releases/tag/v0.2.0). The test builds the optional [forwarders](../compat) and verifies the resulting ZIP against the old binary. The ZIP is a GitHub release asset only. The public check uses NuGet.org and the original archived forwarders.

The Copilot sample downloads the pinned GitHub Copilot runtime at build time. If the runtime is unavailable, `dotnet build Mofta7.slnx -p:CopilotSkipCliDownload=true` and `dotnet test Mofta7.slnx --no-build --filter 'Category!=CopilotRuntime'` run the subset that does not launch it. CI and release run the complete suite.

For the HTTPS browser check, use Python 3.11+, a .NET development certificate and a free port 7457. After the Release build:

```sh
dotnet dev-certs https
python -m pip install playwright==1.58.0
python -m playwright install chromium --only-shell
python scripts/verify-dashboard.py
```

The browser fixture uses a local development certificate and ephemeral accounts. The CI workflow runs the suite on Windows and Linux and the browser check on Linux. Tenant-dependent checks are described in [M365Agent](../samples/M365Agent).

## Release checklist

1. Set the shared `Version` in `Directory.Build.props`, update dependencies in `Directory.Packages.props` as needed and run `dotnet restore Mofta7.slnx --force-evaluate` to refresh project locks. Commit the resulting lock files. Verify and review CI on `main`.
2. Configure [NuGet trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) for owner `MoaidHathot`, repository `Mofta7`, file `release.yml`, environment `nuget`, package glob `Mofta7*`, with permission to publish new packages and versions. The GitHub environment permits only branch `main`. Set the environment variable **in GitHub Actions variables** `NUGET_USER` to the NuGet profile name that owns the policy. No long-lived NuGet key is used.
3. Dispatch [Release](../.github/workflows/release.yml) on `main` with the exact approved version. For example `gh workflow run release.yml --ref main -f version=0.3.0`.
4. The read-only job checks the version and tag, runs the full .NET suite and tests the exact NuGet packages. Only the publish job can request an OIDC token; it downloads the same-run artifact by ID, checks the package list, uses `NuGet/login` and pushes in dependency order. Packages are immutable. Use **Re-run failed jobs** to recover from a partial upload, keeping the original artifact. Do not change an already uploaded version.
5. The next job restores from NuGet.org with an isolated cache, allowing time for indexing, checks the repository commit and compares public DLLs to the tested artifact. Only then does the workflow tag the tested SHA and attach all packages to a GitHub release. If registration takes longer than the bounded window, check NuGet validation and rerun the failed jobs.

## Retiring the 0.2 package IDs

Keep old versions available for pinned builds. After the replacements have been verified publicly, the package owner can [mark the retired versions as deprecated](https://learn.microsoft.com/nuget/nuget-org/deprecate-packages) in the NuGet gallery, using the replacements in the [upgrade guide](upgrading.md). Point `Mofta7.Http` to `Mofta7.Core` and `Mofta7.Policies`, `Mofta7.Coordination` and `Mofta7.Inbox` to `Mofta7`. The release workflow only publishes new versions of the seven active IDs.
