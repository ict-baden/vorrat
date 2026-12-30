# Development

The rules of the project are in [`CLAUDE.md`](../CLAUDE.md), the design in [`ARCHITEKTUR.md`](../ARCHITEKTUR.md) (both German). This page explains how to build, test and extend the server.

## Build and run

```bash
dotnet build Vorrat.slnx -c Release
dotnet run --project src/Vorrat -- --demo
```

The foundation (data, sign-in, rights, audit log, operation, building blocks of the interface) comes from [Setzerei](https://github.com/ict-baden/setzerei), another project of ICT Baden under the same licence, and keeps its rules.

The demo listens on `http://127.0.0.1:9330`, keeps its data in a folder of its own under the temp directory and deletes it at the end. It ignores `vorrat.json` and all `VORRAT_…` variables, so it never touches a real installation. Accounts and password are printed on the console. Its data speak the language of the system; `--language en|de|es|fr|zh-Hans` chooses another one. The access for Windows computers is closed there unless you name an address with `--client-urls`.

To work on a normal server with a separate folder:

```bash
dotnet run --project src/Vorrat -- --data ./data
```

Debug builds read `src/Vorrat/wwwroot` directly from the source folder: reload the browser to see a change. Release builds carry the files inside the program.

A package for one platform (`win-x64`, `linux-x64`, `linux-arm64`), built on any system:

```bash
dotnet publish src/Vorrat -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish/win-x64
packaging/smoke.sh publish/win-x64/vorrat.exe
```

`smoke.sh` starts the program with a temporary data folder and checks that it becomes ready and delivers the interface in all languages. Debug symbols are inside the libraries, the licence texts next to the program.

## Tests

```bash
dotnet test Vorrat.slnx
node --test tests/ui/*.test.mjs
```

`[DbTheory]` tests run on SQLite. If `VORRAT_TEST_POSTGRES` contains a connection string they run a second time on PostgreSQL; every fixture creates a schema of its own and drops it afterwards. Creating the tables takes a lock for the whole database; on a computer with many cores limit the parallel tests (`dotnet test … -- xUnit.MaxParallelThreads=6`), otherwise some fixtures time out while they wait. On Windows a throwaway instance can be started from the binaries ZIP (`-Binaries` or `VORRAT_PG_BIN`):

```powershell
$env:VORRAT_TEST_POSTGRES = tools/dev/postgres.ps1 start -Binaries C:\pgsql\bin
dotnet test Vorrat.slnx
tools/dev/postgres.ps1 stop -Binaries C:\pgsql\bin
```

It listens on `127.0.0.1` only and does not touch an installed PostgreSQL. The script needs PowerShell 7.

As soon as a version is released, its migrations never change again, and a test with a database of that state belongs to every later one.

### Browser tests

```bash
npm ci --prefix tests/e2e
cd tests/e2e && node --test "*.test.mjs"
```

They start the latest build from `src/Vorrat/bin` on a free port with a data folder of its own and use an installed Chrome, Edge or Chromium without a window. Nothing is downloaded except `playwright-core`. Without a browser or without `npm ci` they skip themselves.

| Variable | Effect |
|---|---|
| `VORRAT_BROWSER` | path of the browser |
| `VORRAT_DLL` | path of another `vorrat.dll` |
| `VORRAT_E2E=required` | fail instead of skipping (used in CI) |
| `VORRAT_E2E_PARALLEL=<n>` | test files that run at the same time; one per four processors by default, at least two |
| `VORRAT_E2E_SHOTS=<folder>` | save a picture of every page object at the end |

One of the tests opens all pages in all languages and reports missing texts, horizontal overflow and script errors. A new page belongs in its list.

`saving.test.mjs` types into the pages while the answer to saving is held back; a new page that stays open after saving belongs in its list. Helpers in `support.mjs`: `startServer()` with `restart()`, which ends the process without warning and starts it again on the same data and address.

`node tools/screenshots/screenshots.mjs <folder>` takes pictures of every page of the demo for a visual check, with `--languages`, `--schemes light,dark`, `--width` and `--full` for whole pages. `product-shots.mjs`, `shrink.py` and `banner.mjs` next to it make the pictures in `docs/assets`; the head of `product-shots.mjs` shows the commands. Every language gets a demo of its own, started with `--language`, so the made-up names fit the interface. In the browser tests the demo is German; `startServer({ demo: true, language: 'en' })` changes that.

### Continuous integration

[`build.yml`](../.github/workflows/build.yml) runs two Linux jobs side by side for pushes to `main` and pull requests: interface tests and server tests on both databases in one, browser tests in the other. For tags `v*`, and when the workflow is started by hand, the tests on Windows, the packages and the container for amd64 and arm64 run at the same time.

For a release, move the entries in `CHANGELOG.md` to a section with the version, set the version in `Directory.Build.props`, and push a tag `v1.2.3`. If every job succeeds, the last one publishes the image under `1.2.3`, `1.2` and `latest`, and the release with the packages, `SHA256SUMS.txt`, a software bill of materials and build provenance. The text comes from the section in the changelog (`python3 .github/scripts/release-notes.py v1.2.3` shows it). A tag such as `v1.2.3-rc1` becomes a pre-release and does not move `latest`.

### What the test project offers

| Class | Purpose |
|---|---|
| `VorratFixture` | A complete server on a real database in a temp folder: `StartAsync(kind)` is set up already, `StartEmptyAsync` is not, `StartNodeAsync` adds a second node, `RestartAsync` restarts on the same data. `Time.Advance(…)` moves the clock. `WindowsSide(address)` is a client on the Windows access. |
| `TestClient` | HTTP client with cookies. `SignInAsync`, `SignInWithAsync(permissions)`, `Anonymous(address)`; answers are checked with `.Ok()` and `.Fails(error)`. |
| `EventReader` | Reads the event stream: `NextAsync("users")`. |
| `ServingServer`, `WindowsClientSimulator` | A server with made-up approvals, computers and files, and a Windows computer that searches, evaluates prerequisites and bundles, downloads in ranges, reports and recovers from faults like the one in the recording. `client.Installed` says what applies to it; rules about the version of Windows it evaluates itself against `client.Windows`, and like the real one it calls cumulative updates for older versions installed (`FakeUpdate.ForWindows`); `MoveTo` takes it to another server. |
| `RealServer` | The server as it is delivered: Kestrel with both sides on `127.0.0.1`, all modules real, used only through its API and by `WindowsClientSimulator` over HTTPS. `PlantTests` takes an update from the replica of Microsoft through the waves, onto a carrier and to a computer behind a server without network. |
| `FakeTarget`, `ShiftedTime` | A web server on `127.0.0.1` that records webhooks; a clock that can be moved. |

`EndpointTests` walks over **all** registered endpoints and checks sign-in, permission, origin and the pending password change. A new endpoint is covered without a new line there; success and outdated version need tests of their own.

Never contact a server of Microsoft or any other computer, not even for a quick try: replicas on `127.0.0.1` only.

## The user interface

Static ES modules without a build step. The building blocks and an example page are described in [`ui/KIT.md`](../src/Vorrat/wwwroot/ui/KIT.md) (German).

## A module

A module consists of a folder in `Vorrat.Core` and one in `Vorrat/Api`. Everything is found by reflection; no central list has to be edited.

| Piece | How |
|---|---|
| Pages | files in `wwwroot/ui/pages`, entered in `ui/pages.js` |
| Module | public class implementing `IModule`, name as in `ModuleCatalog.Order` |
| Endpoints | class implementing `IApiModule`. Every endpoint states its access: `.Require(Permissions.X)`, `.SignedIn()` or `.Anonymous()`. The server refuses to start otherwise. |
| Endpoints for Windows computers | class implementing `IClientEndpointModule`, see [below](#the-windows-access) |
| Tables | classes implementing `IMigration`, numbered from 1 without gaps per module. Append only; never change a released one. |
| Error codes | `public static readonly ErrorCode` in a static class, plus a row in [error-codes.md](error-codes.md) |
| Settings | `services.AddSettings(new SettingsSection<T>("module.name", permission)…)`, read with `ISettings.GetAsync<T>()`. `Restrict(field, permission)` asks for a further permission to change a single field |
| Scheduled tasks | `services.AddScheduledTask<T>()`; runs on exactly one node at a time |
| Event topics | `services.AddEventTopic("name", permission)`, then `IEventHub.Publish`; inside a transaction `PublishAfter(tx, …)`, which waits for the commit |
| Event types | `services.AddEventTypes("name")`, so that alert rules can choose them before they happen for the first time |
| Notices | `services.AddNoticeSource<T>()` |
| Metrics | `services.AddMetricSource<T>()`, names start with `vorrat_` |
| References to stored content | `services.AddContentReference(table, column)`; otherwise the cleanup deletes the content |
| Encrypted columns | `services.AddSecretColumn(table, column)`, so that the server notices a wrong master key |
| Events of the server | `IEventLog.WriteAsync(new OperationalEvent(…))`; texts `event.<type>` and `event.type.<type>`. Alert rules pick them up by themselves. |
| Demo data | class implementing `IDemoSeeder`. While the data is created, the clock of the server starts 90 days ago (`context.Time.TravelTo`), so that approvals, rollouts and history arise through the real services at their own time. Names and remarks are in `demo.<language>.json` (`context.Texts["group.lab"]`); code tells groups and computers apart by fixed keys (`lab`, `lab-04`), never by name. |
| Connections to the outside | ask `Outbound` (Microsoft) or `VorratOptions.RequireReachable` (everything else) right before connecting; the demo must never leave the computer |

### The modules of the update server

The contract of a module is in two files of its folder in `Vorrat.Core`: `Contracts.cs` (interfaces, records, settings, topics, error codes, registration) and `Schema.cs` (tables, with a description of every column that is not obvious). Which module uses which is in section 3 of [`ARCHITEKTUR.md`](../ARCHITEKTUR.md).

- A module changes only its own tables. Reports and list filters may read tables of others in SQL.
- **Up to date** has one definition, `IStandings` in `Reports` ([api-reports.md](api-reports.md#when-is-a-computer-up-to-date)). Do not count again elsewhere.
- **Stamps** (`IStamps`: `catalog.graph`, `content.ready`, `approvals`, `computers.groups`, `sync.selection`) rise in the transaction that changes the data. Whoever keeps something computed in memory compares them on every request.
- **The catalogue graph** (`ICatalog.GraphAsync`) is immutable. Fetch it once per calculation and keep it; `CatalogGraph.Close` collects the parts and prerequisites of a selection.
- `UpdateIdentity` exists in both libraries. In `Vorrat.Core` the one from `Vorrat.Upstream` is meant; `using UpdateIdentity = Vorrat.Upstream.UpdateIdentity;` settles it.
- **Update lists:** `IUpdateExtension` adds filters and fields of other modules to `GET /updates`.
- **Cleaning up:** `ICatalogUsage` and `IContentUsage` protect what a module still needs. `IContentUsage.WantedAsync` names what is loaded, delivered and exported, `KeptAsync` what is only not deleted.
- **Stored times:** never wait for a time from the database without a limit. If it lies further ahead than anybody could have set it (`Clock.Ahead`), the clock was wrong for a while; treat it as due.

In the tests, `server.AddUpdatesAsync([.. FakeCatalog.Standard()])` fills the real catalogue with made-up updates. `Fakes/Modules.cs` has replicas in memory of `IContentFiles`, `IComputers` and `IApprovals`, to be passed as `services` to `VorratFixture.StartAsync`. `FakeUpstream` is the replica of Microsoft's service; point `UpstreamEndpoints` to it, as `UpstreamServer` in `tests/Vorrat.Tests/Sync` does. Without that, the fixture leaves the sync without a target and allows no file server, so that no test can reach Microsoft by mistake.

### The Windows access

Windows computers and people never meet at the same address. Kestrel marks every connection with the side its listener belongs to, and the two sides have separate pipelines and separate routing:

```csharp
public sealed class ServingEndpoints : IClientEndpointModule
{
    public void Map(IEndpointRouteBuilder endpoints) => endpoints.MapPost("/ClientWebService/client.asmx", …);
}
```

- There are no cookies, no session, no `IAccess` and no headers for browsers. Whoever asks is unknown.
- Bodies may have 4 MiB; `RequestSizeLimitAttribute` as metadata sets another limit for one endpoint. A request ends after 60 seconds.
- Requests are limited per address (`clientRequestsPerMinute`); fifty requests below `/Content` count as one, because Windows loads large files in thousands of pieces. Another rule replaces it as `IClientRateLimit`.
- Before the setup the answer is 503 everywhere. Errors have a status and no text.
- The server refuses to start if such an endpoint begins with `/api`.

`ListenerTests` show how such endpoints are tested, without and with a real connection.

### Database

The same SQL runs on SQLite and PostgreSQL. The conventions:

- ids are `TEXT` (`Ids.New()`), times `BIGINT` milliseconds, booleans `INTEGER` 0/1, enumerations text
- placeholders in statements: `{BLOB}` for the column type, `{IN parameter}` for lists (`JsonList.Of(…)`), `{FOLD expression}` for comparisons without case
- names that have to be unique get a `name_key` column filled with `NameKey.Of`, with a unique index
- `Db.WriteAsync` may run the function again after a conflict on PostgreSQL. It must not have side effects outside the database: no sending, loading or publishing.
- lists go through `ListDefinition`, which holds the allowed filter and sort fields and pages by key

SQLite sorts names by code point, PostgreSQL by the collation of the database. Paging is stable on both; do not rely on a particular order of names in code.

### Rights

Services in `Vorrat.Core` check rights through `IAccess`; the declaration at the endpoint is only the first gate. What somebody must not see is reported as `common.notFound`.

A new permission goes into `Permissions`. The administrator role gets it automatically. **Other built-in roles do not get it in existing installations**, because an update must not extend rights silently; mention it in the changelog.

### Audit log

Every change calls `IAuditLog.AppendAsync(tx, actor, entry)` in its own transaction. The entries form a chain, so writers wait for each other at this point: append as late as possible. Passwords and keys are recorded with `AuditChanges.Secret`, never with values.

### Texts

Texts are only in `src/Vorrat/wwwroot/i18n/<module>.<language>.json`, for the browser and the server alike (`ITexts`). Texts for the console and the log are German and stay in the code; only the help of the command line is English, and the demo announces itself in its own language.
