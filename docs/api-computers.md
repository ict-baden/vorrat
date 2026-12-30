# Computers and approvals API

Conventions for lists, errors, versions and times: [api-foundation.md](api-foundation.md#1-conventions). Titles and explanations of errors come in the language of `?language=`, otherwise in that of `Accept-Language`. Changing something needs the version it is based on (`version` in the body, `If-Match` or `?version=`).

## Computers

New computers appear by themselves when they report; there is no call to create one.

| Call | Permission | |
|---|---|---|
| `GET /computers` | `computers.view` | list, see below |
| `GET /computers/{id}` | `computers.view` | adds `clientId`, `assignedBy` (`server`, `policy`), `requestedGroup`, language, hardware, `firstSeenAt`, `lastSyncAt`, `restartedAt`, `searchError` |
| `GET /computers/{id}/updates` | `computers.view` | `{id, title, kb, severity, state, at, error}`; filters `state`, `kb`, `severity`, `title`, `at`; sort `at`, `title`, `kb`, `state` |
| `GET /computers/{id}/events` | `computers.view` | what happened, newest first: `{id, at, type, update, error}`; text `computers.event.<type>` |
| `PUT /computers/{id}` | `computers.manage` | `{version, note?, groupId?}` |
| `POST /computers/assign` | `computers.manage` | `{ids, groupId}`: all or none → `{moved}` |
| `POST /computers/bulk` | `computers.manage` | `{action: "delete", ids}` |
| `DELETE /computers/{id}` | `computers.manage` | it comes back when it reports again |

```json
{ "id": "…", "name": "PC-01", "group": { "id": "…", "name": "Test", "nameKey": "computers.group.test" }, "address": "192.0.2.10",
  "os": "Microsoft Windows 11 Pro", "osBuild": 26300, "windowsVersion": "10.0.26300.1234", "lastSeenAt": "…", "lastReportAt": "…", "silent": false,
  "duplicate": { "otherName": "PC-02", "at": "…", "adviceKey": "computers.duplicate.advice" }, "note": null,
  "updates": { "needed": 3, "downloaded": 0, "installedPendingRestart": 1, "installed": 41, "failed": 0 }, "version": 1 }
```

- `nameKey` stands instead of the name while nobody has renamed a built-in group.
- `standing`: whether everything approved for its group is installed, `current`, `behind`, `failed` or `silent`, by the same measure as the [reports](api-reports.md#when-is-a-computer-up-to-date). `GET /computers?standing=failed&standing=behind` keeps only those.
- `osBuild`, `windowsVersion`: the running Windows as the computer names it with every search. An update that cannot be meant for this build never appears as `installed`, whatever the computer says ([why](windows-access.md#what-a-computer-reports)).
- `silent`: no contact for longer than the setting `computers.registration` allows. `duplicate`: two computers use one id, usually clones.
- Filters: `id`, `name`, `group`, `address`, `os`, `osBuild`, `windowsVersion`, `language`, `requestedGroup`, `model`, `firstSeenAt`, `lastSeenAt`, `lastReportAt`, `silent`, `duplicate`, `searchFailed`, `state` (any update in this state); with the id of an update: `needs`, `failed`, `installed`, `restartFor`. Sort: `name` (default), `groupPosition`, `address`, `os`, `osBuild`, `windowsVersion`, `language`, `requestedGroup`, `model` and the times.
- `GET /updates` gains the filter `computerState`: updates in this state on at least one computer.

### Connecting computers

With `computers.manage`. Nothing here changes the server or a computer.

| Call | |
|---|---|
| `GET /connect` | `{addresses: [{url, encrypted, local}], certificate, authority, restartRequired, assignment}`. Suggested addresses, those the computers can use first; empty while the Windows access is closed. `assignment` is `server` or `policy`: only with `policy` does the group in the scripts take effect |
| `POST /connect/files` | `{server, groupId?, mode: "automatic" \| "notify", day?, hour?}` → `{script, registry, undoScript, undoRegistry, authority, policies, schedule, warnings}` |

Each file is `{fileName, text, content}`; `content` is Base64 with the encoding Windows expects (PowerShell: UTF-8 with a mark, registry: UTF-16). `authority` is the certificate to distribute, `null` with plain HTTP or a certificate of your own. The PowerShell script brings it along, the registry file cannot. `policies` lists the group policies with the same effect: `{id, name, path}`, in English.

- Leave out `day` **and** `hour` to get the time that fits the maintenance windows of the group; without windows it is 03:00 every day. With `hour` alone the installation is daily.
- `schedule: {mode, day, hour, searchHours, withinWindow}` is what the files contain. With `withinWindow` the computers restart right after installing, even if somebody is signed in.
- `warnings: [{key, args}]` names what does not fit the windows, texts `approvals.schedule.*`: `tooShort`, `outside`, `tooEarly`, `tooLate`, `unused`, `zones`. `install.warnings` in `GET /maintenance` has the same form.

### Groups

`GET /computer-groups`, `GET /computer-groups/{id}` with `computers.view`; `POST`, `PUT`, `DELETE …?version=&moveTo=` with `computers.manage`.

`{id, name, nameKey, description, wave, position, builtIn, computers, createdAt, updatedAt, updatedBy, version}`; `wave` is `test`, `pilot`, `production` or `null`. Every server starts with one group per wave and the group for new computers, which cannot be deleted. Deleting a group moves its computers to `moveTo`, by default to that group, and removes its approvals and maintenance windows.

## Approvals

| Call | Permission | |
|---|---|---|
| `POST /approvals` | `updates.approve` | `{updateIds, groupIds \| allGroups: true, action?: "install" \| "detectOnly", deadline?, comment?, acceptEula?}` → `{changed, content: {files, bytes, openBytes}}`; all or none |
| `POST /approvals/decline` | `updates.decline` | `{updateIds, comment?}`: for all groups, removes approvals and takes the updates out of running rollouts |
| `POST /approvals/reset` | `updates.approve` or `updates.decline` | `{updateIds, groupIds?, comment?}`: withdraws decisions; without `groupIds` for all groups, including a decline. Each kind of decision needs its own permission |
| `POST /approvals/copy` | `updates.approve` | `{fromGroupId, toGroupId}` → `{changed}`: gives a group, usually a new one, the approvals another group already has. Decisions the second group has stay; approvals from open rollouts arrive with their wave; a deadline less than a day away is dropped |
| `GET /approvals/replaced` | `updates.view` | approved updates whose successor is approved in the same groups, not counting open rollouts; suggested for declining: `{id, title, kb, replacedBy, groups}` |
| `GET /approvals/history/{updateId}` | `updates.view` | everything decided about an update, newest first, including what was withdrawn: `{items: [{at, action, groups, actor, deadline, rollout, comment}]}`; `groups: null` stands for all groups, `action` as in the evidence |
| `GET /approvals/groups/{groupId}` | `updates.view` | what applies now: `{windowOpen, nextWindowAt, items: [{id, title, kb, reason, deadline, since, content}], undecided}` |

`reason`: `approved`, `waitingForWindow`, `waitingForWave`, `paused`, `detectOnly`; texts `approvals.reason.*`. Computers get an approved update once its files are here (`content: "ready"`). `deadline` is what computers are told: a deadline after the end of the present window is held back until the window it falls into, see [windows-access.md](windows-access.md#maintenance-windows).

A new group starts without approvals. Rules with `allGroups` add theirs within a minute; for everything else offer `POST /approvals/copy` after creating it.

`GET /updates` gains the filters `decision` (`undecided`, `approved`, `detectOnly`, `declined`), `approvedFor` (group) and `rollout`.

### Rollouts

`GET /rollouts` (filters `state`, `name`, `update`, `rule`, `wave`, `createdAt`, `finishedAt`), `GET /rollouts/{id}` with `updates.view`; `POST /rollouts` and `POST /rollouts/{id}/pause|resume|next|cancel?version=` with `updates.approve`.

```json
{ "name": "May", "updateIds": ["…"], "acceptEula": false,
  "plan": { "waves": [ { "wave": "test", "automatic": true, "waitHours": 72 }, { "wave": "pilot", "automatic": false, "waitHours": 72 }, { "wave": "production", "automatic": true, "waitHours": 72 } ],
            "minInstalledPercent": 80, "maxFailed": 0, "deadlineDays": null } }
```

`plan` and each of its fields may be left out. A wave says what has to happen before the **next** one starts; waves without a group are left out.

- The waiting time begins when all files are here and every group of the wave with computers has had a maintenance window.
- After it the next wave starts if at least `minInstalledPercent` of the computers in the present wave have installed all updates that apply to them. Computers to which nothing applies do not count; computers that have not reported count as not finished. The last wave ends with its waiting time.
- Computers that joined a group through their own policy after the wave had begun count neither as finished nor as failed until somebody assigns them (`POST /computers/assign`, also to the group they are in). If a wave has only such computers, the next one does not start by itself.
- More than `maxFailed` computers with an error stop the rollout at any time: `state: "paused"`, `pausedReason: "tooManyFailed"`, event `approvals.rolloutPaused`. No further computer is offered the updates; one that already has the offer can still install until its next search.
- Too few finished computers: `pausedReason: "tooFewInstalled"`, event `approvals.rolloutStalled`. The next wave does not start, but computers of the present ones keep installing.
- `resume` accepts the errors so far and starts the waiting time again. If the same computer fails once more, that is a new error. `next` starts the next wave at once. `cancel` withdraws the approvals of the rollout. After restoring a backup, running rollouts are paused (`restored`).

The detail adds per wave `groups`, `waitUntil` and, with `computers.view`, `computers: {installed, failed, open, notApplicable, unconfirmed, relevant, percent}` (`unconfirmed`: not counted, see above; text `approvals.rollout.unconfirmed` with `count`); also `updateList` and `events` (`approvals.rollout.event.<type>` with `args`).

### Rules

`GET /approval-rules`, `GET /approval-rules/{id}`, `POST /approval-rules/preview` with `updates.view`; `POST`, `PUT`, `DELETE`, `POST /approval-rules/{id}/run` with `updates.approve`.

```json
{ "name": "Virus definitions everywhere", "enabled": true,
  "definition": { "products": [], "classifications": ["e0789628-ce08-4437-be74-2495b842f43b"], "severities": [],
                  "action": "approve", "allGroups": true, "groupIds": [], "deadlineDays": null, "rollout": null } }
```

All conditions have to hold, one value of each is enough, an empty one always holds; at least one product or classification is needed. With `"action": "rollout"`, `rollout` holds a plan as above. Severities: `critical`, `important`, `moderate`, `low`, `none`.

- A rule decides within a minute about updates that arrived after it was created, changed or switched on. A new revision does not make an old update new. `run` applies it once to everything present and returns `{updates}`.
- With `allGroups`, groups created later get what the rule has approved before.
- It never overrules anybody: decided and declined updates and those in a rollout stay as they are. What somebody withdraws, or a rollout somebody cancels, does not come back through any rule until somebody calls `run`. If no group has the approval any more, this holds for groups created later, too.
- Previews of new versions are never matched. An update counts as replaced only if a successor is approved for the group (not counting open rollouts) or the same rule approves that successor. A rule that starts rollouts also waits while a successor is being rolled out, so that the old update does not travel beside it. A successor nobody has decided on, or a declined one, does not hold an update back.
- An approval given by a rule disappears once a successor is approved for the same group outside an open rollout and its files are here. If the successor is declined or withdrawn later, the rule approves the old update again.
- While the catalogue is only partly imported, because the server was restarted during a sync or an import, rules and new waves wait. A notice appears if that lasts longer than an hour.
- `preview` takes a definition, saved or not, and returns `{total, applies, replaced, items: [{id, title, kb, severity, createdAt, effect, replacedBy}]}`; `effect` is `applies`, `alreadyDecided`, `inRollout`, `eulaRequired` or `replaced`. Replaced ones are listed last, name their successors in `replacedBy` and are not part of `total`.

### Maintenance windows

`GET /maintenance?from=&to=` with `computers.view` (default: the next seven days, at most 62); the rest with `computers.manage`.

```json
{ "from": "…", "to": "…",
  "groups": [ { "group": { "id": "…", "name": "Test", "nameKey": "computers.group.test" }, "open": false, "until": "…", "nextAt": "…",
      "windows": [ { "id": "…", "groupId": "…", "days": ["saturday"], "weekOfMonth": null, "start": "22:00", "end": "06:00", "durationMinutes": 480, "timeZone": "Europe/Berlin", "version": 1 } ],
      "openings": [ { "start": "…", "end": "…" } ], "blocked": [ { "start": "…", "end": "…" } ],
      "install": { "day": "sunday", "hour": 1, "searchHours": 2, "warnings": [] } } ],
  "blackouts": [ { "id": "…", "groupId": null, "startsAt": "…", "endsAt": "…", "reason": "Stocktaking", "version": 1 } ] }
```

- `POST /maintenance/windows` `{groupId, days, start, durationMinutes, weekOfMonth?, timeZone?}`, `PUT` and `DELETE /maintenance/windows/{id}`. `weekOfMonth`: 1 to 4, or 5 for the last. 15 minutes to one week; less than three hours is too short for some computers.
- `POST /maintenance/blackouts` `{startsAt, endsAt, groupId?, reason?}`, `PUT` and `DELETE /maintenance/blackouts/{id}`. Without `groupId` it holds for all groups.
- `openings` are the times that remain after the blackouts. `blocked` lists the regular windows a blackout covers fully or in part, with their usual times.
- `timeZone` in the answer is the time zone of the server, used for new windows that name none.
- A group without windows may install at any time, except during a blackout. A deadline does not open a window.
- Start and end are times on the clock: a window from 22:00 to 06:00 ends at 06:00 on the night the clocks change, too. A start or end in the hour that is skipped moves to its end; of an hour that happens twice, the first one counts. A window that lies entirely in the skipped hour is left out that night.

Maintenance windows decide when installations are **offered**. When a computer looks for updates, installs and restarts is up to its policy: [windows-access.md](windows-access.md#maintenance-windows). `install` (`null` without windows) is what that policy has to contain, `day: null` stands for every day. After a window has changed, the computers need the new values; the server cannot send them.

## Events

Topic `computers`: `{computer}` (at most one message per second; `null` stands for several) or `{group}`. Topic `approvals`: `{update}`, `{updates}` (a number), `{rollout}`, `{rule}`, `{window}` or `{blackout}`.
