# Transfer API

Creating and importing signed packages for networks without a connection to the outside. Conventions for lists, errors and times: [api-foundation.md](api-foundation.md#1-conventions). The file format and how to check a package by hand: [transfer-format.md](transfer-format.md).

Permissions: `transfer.export` creates packages, `transfer.import` imports them and decides whom to trust. Where nothing is said, either is enough. Everybody sees only packages of the direction he has the permission for; others are 404.

## Identity and folders

| Request | Answer |
|---|---|
| `GET /transfer` | `{ "identity": { "name", "fingerprint", "publicKey", "lastCounter", "createdAt" }, "sources": [ { "name": "approvals", "optional": true } ] }`. The key is created with the first call. |
| `GET /transfer/identity/file` | Key file of this server, for another server |
| `GET /transfer/inventory` [`transfer.import`] | Inventory of this server, for the one that creates the packages |
| `GET /transfer/folders` | `{ "items": [ { "path", "available", "freeBytes", "fileSystem", "maxFileBytes", "packages": [ { "location", "name", "files", "bytes", "modifiedAt" } ] } ] }`. `packages` are found by file name, not verified, and only shown with `transfer.import`. |

An administrator sets the folders under `PUT /settings/transfer.folders` (`{ "folders": ["/media/usb"] }`, permission `operations.settings`). The server reads and writes packages only there and below, and follows no links.

## Other servers

```json
{ "id": "…", "name": "Office", "fingerprint": "04711 65123 00815 31337 12345 54321 00042 60000",
  "trusted": true, "trustedAt": "…", "trustedBy": { "id": "…", "name": "Anna Muster", "kind": "user" },
  "acceptApprovals": false, "lastImported": 12, "lastExported": null, "inventoryAt": null, "createdAt": "…", "version": 3 }
```

| Request | Effect |
|---|---|
| `GET /transfer/peers`, `GET /transfer/peers/{id}` | |
| `POST /transfer/peers` | Body: a key file or an inventory (`application/octet-stream`). Adds the server, not trusted, or replaces its inventory. |
| `POST /transfer/peers/{id}/trust` [`transfer.import`] | `{ "fingerprint": "04711 65123 …" }`, the one somebody has compared; spaces do not matter. A different one is 422 `transfer.fingerprintWrong`. |
| `POST /transfer/peers/{id}/revoke` [`transfer.import`] | Withdraws trust and `acceptApprovals`. A running import from this sender fails. |
| `PATCH /transfer/peers/{id}` | `{ "name", "acceptApprovals", "version" }`. `acceptApprovals` needs `transfer.import`, `updates.approve` **and** `updates.decline`. |
| `DELETE /transfer/peers/{id}?version=` [`transfer.import`] | Only after withdrawing trust (409 `common.inUse`) |

## Creating – permission `transfer.export`

`POST /transfer/exports/estimate` and `POST /transfer/exports` take the same body:

```json
{ "peerId": "…", "content": "missing", "sources": ["approvals"], "partBytes": 4294967295, "folder": "/media/usb" }
```

- `content`: `all` approved updates, or only what is `missing` at the receiver (needs `peerId`): what neither its inventory nor any package created for it since then contains. Without an inventory that is everything new since the last package.
- `partBytes`: largest file, at least 1 MiB; `null` for a single file. On FAT32 the server limits it by itself. At most 999 parts.
- `sources`: names from `GET /transfer`. `approvals` also needs `updates.view`.
- `folder`: `null` creates a package for download, ready at once. Otherwise it is written in the background.

Estimate: `{ "contents": { "updates", "revisions", "files", "fileBytes", "sources", "assumed" }, "packageBytes", "parts", "partBytes", "leftOutBytes", "missingFiles", "freeBytes" }`. As long as `missingFiles` is not 0, creating is 409 `transfer.filesMissing`.

## Importing – permission `transfer.import`

The source is `{ "location": "/media/usb/vorrat-office-000012" }` (a file, any of the parts, or a folder) or `{ "uploadId": "…" }`.

`POST /transfer/imports/inspect` reads only the signed list and enters an unknown sender in the list of other servers:

```json
{ "name": "vorrat-office-000012", "sender": { "id": "…", "trusted": false, "…": "" }, "receiver": { "name", "fingerprint" }, "counter": 12, "createdAt": "…",
  "contents": { "…": 0 }, "packageBytes": 4928556544, "problems": [ { "code": "VOR-6002", "key": "transfer.senderUnknown", "args": { "name", "fingerprint" } } ] }
```

`POST /transfer/imports` starts; the first of the `problems` is an error here. After an interruption call it again: files already taken over are not copied a second time.

### Upload in pieces

1. `POST /transfer/uploads` with `{ "files": [ { "name": "vorrat-office-000012.vorrat", "size": 4928556544 } ] }` → `{ "id", "files": [ { "name", "size", "received" } ], "complete" }`
2. `PUT /transfer/uploads/{id}/files/{index}?offset=<received>`: the next piece as body, up to `maxRequestMegabytes` (64 by default). If `offset` is not what has arrived, 409 `common.changed`; then ask with
3. `GET /transfer/uploads/{id}` and continue from `received`.

`DELETE` discards an upload. After a successful import it disappears by itself, abandoned ones after 7 days. At most 5 at a time.

## Packages

`GET /transfer/packages` (filters `direction`, `state`, `peer`, `counter`, `startedAt`; sort `-startedAt`), `GET /transfer/packages/{id}`:

```json
{ "id": "…", "name": "vorrat-office-000012", "direction": "export", "state": "running", "phase": "writing",
  "peer": { "id": "…", "name": "Plant" }, "counter": 12, "location": "/media/usb/vorrat-office-000012",
  "requestedBy": { "…": "" }, "startedAt": "…", "finishedAt": null, "doneBytes": 1073741824, "totalBytes": 4928556544, "packageBytes": 4928556544,
  "contents": { "…": 0 }, "newUpdates": null, "notes": [ { "key": "transfer.note.otherReceiver", "args": { "name": "…" } } ], "error": null, "resumable": false,
  "parts": [ { "number": 1, "name": "vorrat-office-000012.001.vorrat", "size": 4294967295 } ] }
```

- `state`: `running`, `succeeded`, `failed`, `cancelled`. `phase`: `writing` for exports; `verifying`, `copying`, `finishing` for imports. An import counts every byte twice.
- `parts` only for a single export.

| Request | Effect |
|---|---|
| `GET /transfer/packages/{id}/parts/{number}` | Download a part of an export; `Range` works |
| `GET /transfer/packages/{id}/note` | Data for the accompanying note: `{ "packageId", "name", "counter", "createdAt", "sender", "receiver", "checksum", "contents", "updates": [ { "id", "title", "kb", "severity" } ], "parts", "totalBytes", "signatures": ["created", "carried", "imported"] }`. `checksum` is the SHA-256 of `paket.json` and the same on both sides. |
| `POST …/{id}/cancel` | Until `finishing`; then 409 `common.changed` |
| `POST …/{id}/resume` | Continue writing a failed or cancelled export |
| `GET …/{id}/suggestions` | `{ "items": [ { "source": "approvals", "state": "suggested", "lines": [ { "key", "args" } ] } ] }`; `state`: `applied`, `suggested`, `outdated` |
| `POST …/{id}/suggestions/{source}/apply` | Take over a suggestion with the caller's own permissions → `{ "notes": [ … ] }` |

### Approvals from packages

`approvals` is always the complete state of the sender: the approvals of all updates it hands over and everything it has declined. On the receiver:

- Where nobody has decided, the decision of the sender applies and stays connected to him. If a later package of the same sender changes, declines or no longer contains it (withdrawn, or its rollout is paused), exactly this decision changes here too.
- What somebody or a rule here has decided stays. Confirming a decision from a package by hand makes it a decision of this server.
- A deadline that has passed or is less than a day away is dropped, because Windows would install and restart at once. A deadline that already applies here is not touched.
- Groups are matched by name.

`notes` of an import or of applying a suggestion can contain, besides `transfer.note.*`:

| Key | Values | Meaning |
|---|---|---|
| `approvals.transfer.imported` | `count` | decisions taken over |
| `approvals.transfer.stopped` | `count`, `updates` | no longer approved here, because the sender declined or withdrew them |
| `approvals.transfer.conflict` | `count`, `updates`, `sender` | stopped at the sender, but still approved here. Also raises the event `approvals.transferConflict`. |
| `approvals.transfer.deadlineDropped` | `count` | approved without the deadline from the package |
| `approvals.transfer.filesMissing` | `count`, `updates` | approved, but the files are gone on this server without a network; it needs a package made with a new inventory |
| `approvals.transfer.groupsMissing` | `groups` | groups that do not exist here |
| `approvals.transfer.eulaOpen` | `count` | somebody has to accept the licence terms first |

`updates` are KB numbers, twenty at most. `lines` of a suggestion can also contain `approvals.transfer.withdraw` (`count`, `updates`). While the approvals are only a suggestion, `conflict` names everything the sender has stopped and this server still distributes. An update the sender replaced by approving its successor for the same group does not count as stopped.

`transfer.note.filesGone` (`count`): the package assumes files this server without a network has deleted, because their updates are declined or replaced here. That does not prevent the import. Any other missing file is `transfer.baseMissing`.

Only one package is written or imported at a time; otherwise 409 `transfer.running`.

## Events

Topic `transfer`: `{ "package": "…" }` with every progress, at most once a second, and `{ "peer": "…" }`. Operational events `transfer.imported` and `transfer.rejected`, and `approvals.transferConflict` from the approvals.
