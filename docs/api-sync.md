# Sync and update files API

Getting updates from Microsoft and keeping their files. Conventions for lists, errors, versions and times: [api-foundation.md](api-foundation.md#1-conventions).

Connection, schedule and limits are settings (`GET`/`PUT /settings/{key}`, permission `sync.manage`):

| Section | Fields |
|---|---|
| `sync.connection` | `mode` (`online`, `offline`), `proxyUrl`, `proxyUser`, `proxyPassword` |
| `sync.schedule` | `enabled`, `hour` (first run of the day), `runsPerDay` (1 to 24, spread evenly) |
| `content.files` | `parallelDownloads`, `maxMegabitsPerSecond` (0 = no limit), `fromHour`, `untilHour` (the same hour = around the clock), `minFreeGigabytes`, `keepUnusedDays` |

With `mode: offline` the server never opens a connection to the outside. Running syncs and downloads stop at once.

## First setup

1. `POST /sync/runs` with `{ "scope": "categories" }` loads products and classifications.
2. `GET /sync/selection` shows them; `suggested` marks a sensible start: the versions of Windows that still get updates, Microsoft Defender Antivirus, and security, critical, definition updates and update rollups. Nothing is selected by itself.
3. `PUT /sync/selection` stores the choice. From then on the schedule applies.
4. `POST /sync/runs` with `{ "scope": "full" }` loads the updates now instead of at the next time in the schedule.

## Sync – permission `sync.manage`

`GET /sync`

```json
{ "mode": "online", "configured": true, "current": null, "last": { … }, "lastSuccessAt": "2026-12-30T02:04:11.000Z", "nextAt": "2026-12-31T02:00:00.000Z" }
```

`GET /sync/runs` (filters `trigger`, `scope`, `state`, `startedAt`, `finishedAt`, `newUpdates`, `rejected`; default `-startedAt`), `GET /sync/runs/{id}`

```json
{ "id": "…", "trigger": "schedule", "scope": "full", "state": "succeeded", "requestedBy": null,
  "startedAt": "…", "finishedAt": "…", "done": 412, "total": 412, "receivedBytes": 18350080,
  "newUpdates": 12, "rejected": 0, "error": null, "detail": null }
```

- `trigger`: `schedule`, `manual`, `command`. `scope`: `categories`, `full`. `state`: `running`, `succeeded`, `failed`, `cancelled`.
- `total` is 0 until Microsoft has named the revisions, and rises once more after the categories.
- `error` has the form `{ code, key, args }`; `detail` is technical text for troubleshooting.
- A failed run loses nothing: the next one continues with what is missing. A scheduled run that failed is repeated after an hour. After a restart of the server a run goes on by itself.
- Runs older than 180 days disappear.

`POST /sync/runs` `{ "scope": "full" }` → 202 with the run. Errors: VOR-2501 (already running), VOR-2502 (offline), VOR-2503 (nothing selected). With less than 256 MB free next to a SQLite database the run fails with VOR-2504 before it contacts Microsoft.

`POST /sync/runs/{id}/cancel` → the run. A finished run stays as it is.

`GET /sync/selection?language=de`

```json
{ "version": 3, "configured": true,
  "products": [ { "id": "72e7624a-…", "name": "Windows 11", "kind": "product", "parentId": "6964aab4-…", "updates": 40, "selected": true, "suggested": true, "synced": true } ],
  "classifications": [ { "id": "0fa1201d-…", "name": "Security Updates", "kind": "classification", "parentId": null, "updates": 41, "selected": true, "suggested": true, "synced": true } ] }
```

Entries with `kind: category` (manufacturer, product family) only structure the list. Drivers are not offered. `synced: false` on a selected entry: the next run loads everything for it.

`PUT /sync/selection` `{ "version": 3, "products": ["…"], "classifications": ["…"] }` replaces the selection. Updates of a product that is no longer selected stay in the catalogue but get no news.

## Update files

`GET /content` – permission `updates.view` or `sync.manage`

```json
{ "activity": "loading",
  "space": { "usedBytes": 52613349376, "openBytes": 15032385536, "freeBytes": 412316860416, "reservedBytes": 21474836480 },
  "files": { "missing": 0, "queued": 14, "loading": 4, "ready": 131, "failed": 1 },
  "unusedFiles": 19, "unusedBytes": 14173392076 }
```

`activity`: `idle`, `loading`, `waitingForRetry`, `waitingForWindow`, `diskFull`, `folderUnavailable`, `offline`.

`GET /content/files` – same permission; filters `name`, `state`, `size`, `requestedAt`, `readyAt`, `unusedSince`, `unused`; free text `q`; default `-requestedAt`

```json
{ "items": [ { "sha256": "…", "sha1": "…", "name": "windows11.0-kb9000001-x64.msu", "size": 734003200, "receivedBytes": 104857600, "state": "loading",
  "requestedAt": "…", "readyAt": null, "checkedAt": null, "unusedSince": null, "attempts": 0, "nextAttemptAt": null, "error": null } ], "next": null, "total": 1 }
```

With permission `sync.manage`:

| Request | Effect |
|---|---|
| `POST /content/files/{sha256}/retry`, `POST /content/files/retry` | try one or all failed downloads again now; otherwise after 5 and 20 minutes, 1, 4, 12 and then every 24 hours |
| `GET /content/cleanup` | what a cleanup would delete: `{ files, bytes, items: [{ sha256, name, size, unusedSince }] }`, the 200 largest in `items` |
| `POST /content/cleanup` `{ "all": false }` | delete files no approval needs any more, → `{ files, bytes, items: [] }`. It also runs once a day. |
| `POST /content/check` | compare all files with their checksums in the background. Without it every file is read once a month. |

`all` (for `GET` as `?all=true`) ignores `keepUnusedDays`. On a server without a network, files of updates nobody has decided on are not unused: they stay until the update is declined or replaced, even with `all`.

## Events

- Topic `sync`: `{ run, state }` when a run begins or ends, `{ run, state, done, total, receivedBytes }` at most once a second, `{ selection }` after a change of the selection.
- Topic `content`: `{ state, sha256 }` when a file changes, `{ state: "loading", sha256, receivedBytes, totalBytes }` at most once a second for one of the running downloads.

## Files for Windows computers

On the [Windows access](installation.md#two-addresses), not here: `GET` and `HEAD /Content/{last two characters}/{SHA-1}.{extension}`, only files that are complete and belong to an approved update, everything else is 404. `Range` with one or several ranges, `If-Range`, `If-Match`, `If-None-Match`, `If-Modified-Since` and `If-Unmodified-Since` work; answers always have a `Content-Length`. Ranges that together exceed the size of the file are refused with 416.
