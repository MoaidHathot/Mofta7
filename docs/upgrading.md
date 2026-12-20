# Upgrading Mofta7 0.2 → 0.3

Version 0.3 ships seven packages. Keep the existing C# namespaces; change package references and **rebuild** the application and any first-party libraries together. The 0.2 packages remain available for existing deployments.

| Retired package ID (last version 0.2.0) | Replacement | Namespace retained |
| --- | --- | --- |
| `Mofta7.Http` | `Mofta7.Core` | `Mofta7.Http` |
| `Mofta7.Policies` | `Mofta7` | `Mofta7.Policies` |
| `Mofta7.Coordination` | `Mofta7` | `Mofta7.Coordination` |
| `Mofta7.Inbox` | `Mofta7` | `Mofta7.Inbox` |

1. Remove the four retired IDs from projects and central version files. Update all remaining `Mofta7*` references to the same 0.3 version. Run `dotnet list package --include-transitive` to check for dependencies that still pull in the old implementations. Update those libraries too; mixing 0.2 and 0.3 implementations can cause duplicate type definitions.
2. `Mofta7` now installs the provider-neutral SDK and DI abstractions. Add `Mofta7.Entra`, `Mofta7.OAuth` or `Mofta7.Sqlite` explicitly if you use them. The fluent `AddEntra`, `AddClientCredentials` and `AddSqliteStore` calls are now extension methods provided by those packages, still under `using Mofta7;`. **Binaries that call those three 0.2 instance methods require recompilation.**
3. Restore and rebuild from clean outputs. Existing SQLite journals, account metadata and protected token caches keep their formats. Keep your previous target, provider, profile directory and scope settings to preserve bindings. Review any custom code that persists assembly-qualified type names.

## Optional bridge for binary plug-ins

If an external plug-in uses the moved types and cannot yet be rebuilt, download `Mofta7.Forwarders.0.3.0.zip` from the [matching GitHub release](https://github.com/MoaidHathot/Mofta7/releases/tag/v0.3.0). Extract it into `compat/` in the host project and reference the forwarding assemblies explicitly:

```xml
<ItemGroup>
  <PackageReference Include="Mofta7" Version="0.3.0" />
  <Reference Include="compat/Mofta7.*.dll" Private="true" />
</ItemGroup>
```

Install the integrations the plug-in needs as well. Use the plug-in binary itself, without its old SDK DLLs. These assemblies only forward public types from the four retired assemblies to their new homes. They do not restore the three removed instance methods, rewrite a plug-in's NuGet dependencies or support loading multiple versions into one context. Ordinary rebuilt applications don't need the bridge. Remove it once the plug-ins are rebuilt.

The release checks compare every forwarded type with the actual 0.2.0 exports and run an unchanged 0.2.0 consumer binary against the new SDK. The fixture creates a real journal on 0.2 and verifies grant reuse, mode, history and revocation on 0.3.
