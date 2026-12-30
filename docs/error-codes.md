# Error codes

Every error of the API has the same form:

```json
{
  "error": {
    "code": "VOR-1003",
    "key": "common.invalid",
    "args": {},
    "message": "Please check the marked entries.",
    "fields": { "admin.userName": [{ "key": "common.required", "args": {}, "message": "Please fill in" }] },
    "requestId": "0HNR0K67LO3J8"
  }
}
```

- `code` is stable and never reused. Programs decide by it, not by the HTTP status alone.
- `key` is the key of the translated message in `wwwroot/i18n`; `args` holds the values for its placeholders.
- `message` is the same as a sentence, in the language of `Accept-Language`, for programs without texts of their own. Its wording may change at any time.
- `fields` appears with VOR-1003. Paths use the names of the request, with dots between levels.
- `requestId` also stands in the log next to unexpected errors.

## Ranges

| Range | Area |
|---|---|
| 1000-1999 | General, sign-in, accounts, audit log |
| 2000-2499 | Update catalogue |
| 2500-2999 | Microsoft sync |
| 3000-3999 | Update files |
| 4000-4499 | Computers and groups |
| 4500-4999 | Approvals and rollouts |
| 5000-5999 | Access for Windows computers |
| 6000-6499 | Transfer packages |
| 6500-6999 | Reports |
| 7000-7999 | Operations |

VOR-1900 to VOR-1919 are reserved for the browser: the user interface uses them for failures that never reached the
server, such as a lost connection. The server does not send them.

## Codes

A test compares this table with the code. New codes are declared next to the module that uses them (see
[development.md](development.md)).

| Code | Status | Key | Meaning |
|---|---|---|---|
| VOR-1000 | 500 | `common.internal` | The server hit an unexpected error. The log contains the details under the request id. |
| VOR-1001 | 400 | `common.badRequest` | The request is malformed: invalid JSON, an unknown query parameter or a value of the wrong type. `args.name` names the parameter if it is known. |
| VOR-1002 | 503 | `common.unavailable` | The database cannot be reached at the moment. Trying again later is safe. |
| VOR-1003 | 422 | `common.invalid` | At least one field is invalid. `fields` lists the reasons per field path. |
| VOR-1004 | 404 | `common.notFound` | The object does not exist, or the caller may not know that it exists. |
| VOR-1005 | 409 | `common.changed` | Somebody else changed the object in the meantime. Read it again and repeat the change. |
| VOR-1006 | 409 | `common.nameTaken` | The name is already in use. Upper and lower case and extra spaces make no difference. |
| VOR-1007 | 428 | `common.versionRequired` | Changing an object needs the version it was read with, as `If-Match` or as `version`. |
| VOR-1008 | 429 | `common.tooManyRequests` | Too many attempts or requests. `Retry-After` gives the wait in seconds. |
| VOR-1009 | 503 | `common.setupRequired` | The server has not been set up yet. Only the setup endpoints answer. |
| VOR-1010 | 401 | `security.signInRequired` | Not signed in, or the session has ended. |
| VOR-1011 | 403 | `common.forbidden` | The caller lacks a permission. `args.permission` names it. |
| VOR-1012 | 403 | `security.passwordChangeRequired` | The password has to be changed before anything else. |
| VOR-1013 | 403 | `common.crossSite` | A writing browser request without the header `X-Vorrat: 1` or from a foreign origin. |
| VOR-1014 | 401 | `security.invalidCredentials` | Sign-in refused. The answer never says whether the name, the password or the state of the account was the reason; the audit log does. |
| VOR-1015 | 413 | `common.tooLarge` | The request body is larger than this endpoint accepts. |
| VOR-1016 | 405 | `common.notAllowed` | The address exists, but not with this HTTP method. |
| VOR-1017 | 415 | `common.unsupportedMedia` | The body has the wrong content type; JSON endpoints expect `application/json`. |
| VOR-1018 | 409 | `common.inUse` | The object is still in use elsewhere and cannot be deleted. |
| VOR-1019 | 400 | `common.unknownHost` | The request names a host (`args.host`) that does not belong to this server. Enter the name in `allowedHosts` or as the public address, see [installation.md](installation.md#host-names). |
| VOR-1020 | 403 | `security.setupCodeWrong` | The setup code is wrong. The file `einrichtungscode.txt` in the data folder contains the current one. |
| VOR-1021 | 409 | `security.setupDone` | The server is already set up. |
| VOR-1030 | 409 | `security.lastAdministrator` | The change would leave the server without an active administrator with a local account. Accounts of sign-in providers do not count. |
| VOR-1031 | 409 | `security.notYourself` | Nobody may lock, disable or delete their own account, or set its password without knowing the present one. |
| VOR-1032 | 403 | `security.cannotGrant` | Nobody can grant or take away more rights than they have themselves. |
| VOR-1033 | 409 | `security.roleBuiltIn` | Built-in roles can be changed but not deleted. |
| VOR-1034 | 409 | `security.administratorFixed` | The rights and the state of the administrator role are fixed. |
| VOR-1035 | 409 | `security.externalAccount` | The account comes from an external directory, which manages this property. |
| VOR-1036 | 409 | `security.externalGroup` | Membership in this group comes from an external directory. |
| VOR-1040 | 401 | `security.apiKeyInvalid` | The API key is unknown, expired, disabled or not allowed from this address. The audit log gives the reason. |
| VOR-1041 | 409 | `security.tooManyKeys` | The API client already has the largest number of keys. |
| VOR-1042 | 409 | `security.clientAccess.configured` | The certificate of the listener for Windows computers is set in the configuration (`clientHttps`) and has to be changed there. |
| VOR-1043 | 409 | `security.clientAccess.nameNotCovered` | The certificate authority for the Windows access is valid only for `args.permitted`, not for `args.names`. Another name needs a new authority on every computer, see [installation.md](installation.md#another-name-later). |
| VOR-1050 | 503 | `security.providerUnavailable` | The external sign-in provider cannot be reached. |
| VOR-1051 | 403 | `security.noAccount` | The external sign-in worked, but there is no account and none may be created. |
| VOR-1052 | 409 | `security.accountConflict` | A different account with the same user name already exists. |
| VOR-1054 | 400 | `security.externalSignInFailed` | The external sign-in was cancelled, has expired or returned something invalid. |
| VOR-1055 | 409 | `security.browserOnly` | The function needs a browser session and is not available to API clients. |
| VOR-1056 | 403 | `security.tooManyGroups` | The provider sent a reference instead of the list of groups. See [Sign-in](sign-in.md). |
| VOR-1057 | 409 | `security.syncImplausible` | Comparing with the directory would have locked most accounts and was stopped. |
| VOR-1058 | 409 | `security.syncRunning` | The directory is being compared at the moment. |
| VOR-1059 | 409 | `security.providerInUse` | Accounts still belong to the sign-in provider. |
| VOR-1060 | 409 | `audit.verifyRunning` | The audit log is already being verified. |
| VOR-2001 | 500 | `catalog.numbersExhausted` | All 32-bit numbers for revisions are used up. Windows remembers these numbers, so they are never used again. |
| VOR-2501 | 409 | `sync.running` | A sync with Microsoft is already running. |
| VOR-2502 | 409 | `sync.offline` | The server is set to work without a connection to the outside and takes updates only from packages. |
| VOR-2503 | 409 | `sync.nothingSelected` | No product or no classification is selected. |
| VOR-2504 | 507 | `sync.diskFull` | Less than 256 MB are free next to the SQLite database, so the sync does not start or ends early. Values: `needed`, `free` in megabytes. |
| VOR-2510 | 503 | `sync.unreachable` | Microsoft cannot be reached: name, connection or timeout. |
| VOR-2511 | 502 | `sync.tls` | No secure connection to Microsoft, often because of a proxy that opens encrypted connections. |
| VOR-2512 | 503 | `sync.busy` | Microsoft is overloaded or answers with a temporary error. |
| VOR-2513 | 502 | `sync.rejected` | Microsoft refused the request or the answer cannot be read. |
| VOR-3001 | 507 | `content.diskFull` | Not enough free space for the update files. |
| VOR-3002 | 422 | `content.corrupt` | Size, SHA-1 or SHA-256 of a file does not match the metadata from Microsoft. The file was discarded. |
| VOR-3003 | 503 | `content.unreachable` | The file server of Microsoft cannot be reached. |
| VOR-3004 | 404 | `content.unavailable` | Microsoft no longer has the file or names no address for it. |
| VOR-3005 | 503 | `content.folderUnavailable` | The folder for the update files (`contentFolder`) cannot be reached or written to. |
| VOR-4001 | 409 | `computers.groupFixed` | The built-in group for new computers cannot be deleted and cannot join a wave. |
| VOR-4002 | 409 | `computers.groupInRollout` | A running rollout uses the group. |
| VOR-4501 | 409 | `approvals.notOfferable` | The update (`args.title`) cannot be approved: withdrawn, encrypted, or parts are missing in the catalogue. |
| VOR-4502 | 409 | `approvals.declined` | The update (`args.title`) is declined; withdraw that first. |
| VOR-4503 | 409 | `approvals.eulaRequired` | Somebody has to accept the licence terms of the update (`args.title`). |
| VOR-4504 | 409 | `approvals.alreadyInRollout` | The update (`args.title`) is already part of a running rollout (`args.rollout`). |
| VOR-4505 | 409 | `approvals.rolloutState` | The action does not fit the state of the rollout. |
| VOR-4506 | 409 | `approvals.noWaves` | No group belongs to a wave, so there is nothing to roll out to. |
| VOR-6001 | 422 | `transfer.signatureInvalid` | The signature of the package is wrong. Nothing was imported. |
| VOR-6002 | 409 | `transfer.senderUnknown` | The sender (`args.name`) has not been confirmed. Compare `args.fingerprint` with the one shown on the other server. |
| VOR-6003 | 409 | `transfer.outdated` | Package `args.counter` is older than `args.last`, the last one imported from this sender. |
| VOR-6004 | 422 | `transfer.incomplete` | Parts of the package are missing (`args.missing`). |
| VOR-6005 | 422 | `transfer.fileCorrupt` | A file in the package (`args.file`) is damaged. Nothing was imported. |
| VOR-6006 | 422 | `transfer.unreadable` | Not a package from Vorrat, or one from a newer version. |
| VOR-6007 | 409 | `transfer.running` | A package is already being created or imported. |
| VOR-6008 | 422 | `transfer.folderUnavailable` | The folder cannot be reached or is not allowed for packages. |
| VOR-6009 | 409 | `transfer.filesMissing` | Files of the selected updates are not on this server yet (`args.count`). |
| VOR-6010 | 409 | `transfer.baseMissing` | The package assumes updates or files (`args.count`) this server does not have, because an earlier package never arrived or files were cleaned up. Import the earlier package, or have a new one created with the current inventory. |
| VOR-6011 | 409 | `transfer.inventoryOutdated` | A newer inventory of the same server is already stored. |
| VOR-6012 | 507 | `transfer.folderFull` | Not enough free space for the package or the upload (`args.needed`, `args.free` in MB). |
| VOR-6013 | 409 | `transfer.interrupted` | The server was stopped while it created or imported a package. Creating can be continued, importing started again. |
| VOR-6014 | 409 | `transfer.nothingToSend` | No update is approved, or the receiver already has everything. |
| VOR-7010 | 409 | `operations.noticeNotDismissible` | This notice reports a lasting problem and disappears only when the problem is solved. |
| VOR-7011 | 409 | `operations.taskRunning` | The task is already running. |
| VOR-7012 | 409 | `operations.backupUnsupported` | Vorrat backs up SQLite only; use the tools of PostgreSQL. |
| VOR-7020 | 500 | `operations.secretUnreadable` | A stored secret was encrypted with another master key. |
| VOR-7021 | 429 | `operations.tooManyStreams` | Too many open event streams for one session. |
| VOR-7022 | 422 | `operations.workCrashed` | The server broke down `args.count` times while doing this, for example while reading the same content or running the same task. It is not tried again until another version of the server runs, see [installation.md](installation.md#if-the-server-breaks-down). |
| VOR-7100 | 409 | `mail.notConfigured` | No mail server is set up. |
| VOR-7101 | 502 | `mail.hostUnknown` | The name of the mail server cannot be resolved. |
| VOR-7102 | 502 | `mail.connectFailed` | The mail server does not answer. |
| VOR-7103 | 502 | `mail.tlsFailed` | The encrypted connection failed: invalid certificate, or the port does not offer this kind of encryption. |
| VOR-7104 | 502 | `mail.signInFailed` | The mail server rejected the user name or the password. |
| VOR-7105 | 502 | `mail.senderRefused` | The mail server does not accept the sender address. |
| VOR-7106 | 502 | `mail.recipientRefused` | The mail server does not accept the recipient. |
| VOR-7107 | 502 | `mail.refused` | The mail server rejected the message. |
| VOR-7108 | 409 | `mail.noAddress` | No email address is known for a recipient. |
| VOR-7109 | 409 | `mail.nothingToRetry` | The mail was delivered or never had an address and cannot be sent again. |
| VOR-7120 | 502 | `alerts.webhookUnreachable` | A webhook target does not answer. |
| VOR-7121 | 502 | `alerts.webhookRefused` | A webhook target answered with something other than 2xx (`args.status`). Redirects count as refused. |
| VOR-7122 | 409 | `alerts.webhookOff` | The webhook target was deleted or switched off before the call was sent. |

VOR-7100 to VOR-7109 and VOR-7120 to VOR-7122 also appear as the reason of a failed delivery in the lists of mails and alerts. `args.detail` holds the answer of the other side.

## Codes of the browser

The interface reports these itself. They never appear in answers of the API.

| Code | Key | Meaning |
|---|---|---|
