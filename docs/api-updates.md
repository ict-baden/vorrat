# Updates API

Reading the catalogue of updates. The catalogue changes only through the sync with Microsoft and through transfer packages; there are no updates of your own. Conventions for lists, errors and times: [api-foundation.md](api-foundation.md#1-conventions).

Titles and descriptions come in the language of `?language=` (`en`, `de`, `es`, `fr`, `zh-Hans`), otherwise in that of `Accept-Language`. If Microsoft has no text in that language, it is English.

## `GET /updates` – permission `updates.view`

Updates that can be distributed on their own, in their latest revision. Parts of bundles, categories and detection rules are not listed.

```json
{ "items": [ {
    "id": "ae155ec7-ba71-4b87-b15c-89f468bb97d5", "revision": 201,
    "title": "2026-01 Cumulative Update for Example OS 1 (KB9000001)", "kb": "9000001",
    "severity": "critical",
    "classification": { "id": "0fa1201d-4330-4fa8-8ae9-b877473b6441", "name": "Security Updates" },
    "products": [ { "id": "a0000000-…", "name": "Example OS 1" } ],
    "createdAt": "2026-01-13T18:00:00.000Z", "importedAt": "2026-01-14T03:02:11.000Z",
    "size": 234881024, "reboot": "canRequestReboot",
    "superseded": false, "expired": false, "deployable": true,
    "approvals": { "summary": "partlyApproved", "approvedGroups": 1, "groups": null },
    "computers": { "counts": { "needed": 3, "downloaded": 0, "installedPendingRestart": 0, "installed": 12, "failed": 1, "notApplicable": 4, "unknown": 0 }, "groups": null },
    "content": { "state": "ready", "readyBytes": 234881024, "totalBytes": 234881024 }
  } ], "next": null, "total": 1 }
```

- `severity`: `critical`, `important`, `moderate`, `low` or `null`. `reboot`: `neverReboots`, `canRequestReboot`, `alwaysRequiresReboot`.
- `size` counts every file the server needs. A computer often loads only a part of it.
- `superseded`: a newer update that can be distributed replaces it. `expired`: Microsoft has withdrawn it.
- `deployable: false`: expired, encrypted, or a part or prerequisite is missing in the catalogue. Such updates cannot be approved.
- `approvals`, `computers`, `content` are `null` without the permission or while the server does not have that function yet. `approvals.summary`: `undecided`, `approved`, `partlyApproved`, `declined`. `content.state`: `missing`, `queued`, `loading`, `ready`, `failed`.

`q` searches the title in the chosen language and in English, the KB number with or without “KB”, and the id.

| Filter | Values |
|---|---|
| `id`, `kb`, `classification`, `product` | exact, several separated by commas |
| `title` | text, `~part` |
| `severity`, `reboot` | see above; `null` without severity |
| `createdAt`, `importedAt`, `size` | comparisons |
| `superseded`, `expired`, `beta` | `true`, `false` |

Sort by `createdAt` (default `-createdAt`), `importedAt`, `title`, `kb`, `size`, `urgency` (severity in its order).

## `GET /updates/{id}` – permission `updates.view`

All fields of the list, with `groups` filled, and:

```json
{ "revisionId": 1234, "description": "Install this update to …", "uninstallNotes": null,
  "moreInfoUrl": "https://…", "supportUrl": "https://…", "bulletin": null,
  "canUninstall": true, "hasEula": false, "beta": false,
  "files": [ { "name": "windows-kb9000001-x64.cab", "size": 234881024, "sha1": "…", "sha256": "…", "kind": "payload", "encrypted": false, "state": "ready" } ],
  "supersedes":   [ { "id": "…", "title": "…", "kb": "9000000", "expired": false } ],
  "supersededBy": [],
  "revisions": [ { "revision": 201, "revisionId": 1234, "expired": false, "importedAt": "…" } ] }
```

- `approvals.groups`: `[{groupId, groupName, groupNameKey, action, deadline, approvedAt}]`, every group; `action` is `install`, `detectOnly` or `null`.
- `computers.groups`: `[{groupId, groupName, groupNameKey, counts}]`, groups with computers.
- `groupNameKey` stands instead of the name while nobody has renamed a built-in group.

`files` includes the bundled parts, each file once; `kind` is `payload` or `eula`. `revisionId` is the number Windows computers know the revision by. `?revision=200` shows an older revision.

## `GET /catalog/categories` – permission `updates.view` or `sync.manage`

```json
{ "classifications": [ { "id": "…", "name": "Security Updates", "kind": "classification", "parentId": null, "updates": 41, "excludedByDefault": false } ],
  "products":        [ { "id": "…", "name": "Example OS 1", "kind": "product", "parentId": "…", "updates": 40, "excludedByDefault": false } ] }
```

`products` also contains manufacturers and product families (`kind: category`) as parents. `updates` counts updates that can be distributed.

## `GET /catalog` – permission `updates.view` or `sync.manage`

```json
{ "updates": 479, "superseded": 439, "revisions": 27402, "products": 2, "changedAt": "2026-12-30T03:02:11.000Z" }
```

## Events

Topic `catalog` (`{ "stamp": 12 }`): a new state of the catalogue is in effect. Load lists again.
