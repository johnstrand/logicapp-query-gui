# Logic App Query (GUI)

A Windows desktop app (WPF, .NET 10) for searching the run history of Azure **Logic App Standard** workflows. It is the graphical counterpart of the [LogicAppQuery CLI](https://github.com/johnstrand/logicapp-query): it scans trigger outputs, action inputs and action outputs of each run for a search term.

## Features

- **Sign in as the current user** – choose a method:
  - *Auto*: Azure CLI (`az login`), then Azure PowerShell, then Visual Studio, then an interactive browser login. The first method that works for a tenant is reused.
  - *Azure CLI* only.
  - *Interactive browser*: the account and tokens are persisted, so you are not prompted on every start or tenant switch.
- **Pick a tenant and subscription** from everything your account can access.
- **Hide tenants** you don't use: select one and click *Hide*. Hidden tenants are remembered across restarts. Tick *Show hidden tenants (N)* to show them again (greyed out), and click *Unhide* to bring one back.
- **Browse Logic Apps (Standard only)**, filtered by name or resource group, and their workflows.
- **Search run history** with a time range (presets or a custom local-time range), an optional status filter and match-case. Leave the search box empty to just list runs.
- Results stream in while the search runs. Select a result to view the full run content, optionally pretty-printed, with the search term highlighted. **F3** finds the next occurrence.
- HTTP 429 throttling is retried automatically and shown in the status bar.
- Your last tenant, subscription, app and workflow are remembered.

## Caching

The content of runs in a terminal state (`Succeeded`, `Failed`, `Cancelled`, `Skipped`, `TimedOut`, `Aborted`) is cached locally, so later searches of the same workflow only need to download new or still-running runs. The status bar shows `x fetched, y from cache`.

The cache uses the **same SQLite database and format as the CLI** (`%LOCALAPPDATA%\LogicAppQuery\LogicAppQuery.db`, content encrypted with Windows DPAPI for the current user). Runs cached by either tool are reused by the other.

- Untick **Use cache** to bypass the cache for a search.
- **Clear cache** deletes the cached runs of the selected workflow.

GUI settings and the persisted browser sign-in account are stored in `%LOCALAPPDATA%\LogicAppQueryGui`.

## Build & run

```powershell
dotnet run --project src\LogicAppQueryGui
dotnet test
```

Requires the .NET 10 SDK on Windows. For subscriptions in tenants your Azure CLI session cannot access (e.g. MFA required), use *Auto* or *Interactive browser* sign-in.

## Layout

| Path | Purpose |
|------|---------|
| `src/LogicAppQueryGui/Services/ArmClient.cs` | ARM/Logic Apps REST client (ported from the CLI, adds tenant & subscription listing) |
| `src/LogicAppQueryGui/Services/RunSearcher.cs` | UI-independent search engine (parallel run scanning, content fetching, caching) |
| `src/LogicAppQueryGui/Services/RunCache.cs` | SQLite run cache (CLI-compatible) |
| `src/LogicAppQueryGui/Services/AzureSession.cs` | Per-tenant credentials and ARM clients |
| `src/LogicAppQueryGui/ViewModels/MainViewModel.cs` | MVVM view model (CommunityToolkit.Mvvm) |
| `src/LogicAppQueryGui/MainWindow.xaml` | UI |

## Releases

Prebuilt Windows (`win-x64`) archives are published on the [GitHub Releases](https://github.com/johnstrand/logicapp-query-gui/releases) page:

- `LogicAppQueryGui-<tag>-win-x64.zip` – framework-dependent (requires the .NET 10 Desktop Runtime)
- `LogicAppQueryGui-<tag>-win-x64-self-contained.zip` – self-contained (no .NET runtime pre-install required)
- `SHA256SUMS.txt` – SHA-256 checksums for the release archives

## Contributing & Versioning

- All changes merge into `main` via feature branches and pull requests; the `build-and-test` CI check must pass before merging.
- Merging to `main` automatically runs the Release workflow, which increments the version by `0.1.0` (`0.9.0` → `1.0.0` → `1.1.0` → ...) and creates a tagged GitHub Release.
- To jump to a specific minimum version (for example `2.0.0`), update `<VersionPrefix>` in `Directory.Build.props` on a feature branch or trigger the **Release** workflow manually with `version_override`.
