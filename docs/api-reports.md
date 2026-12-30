# Reports API

Conventions for errors, versions, times and exports: [api-foundation.md](api-foundation.md#1-conventions). Titles and explanations come in the language of `?language=`, otherwise in that of `Accept-Language`.

## When is a computer up to date?

One measure is used everywhere: overview, evidence, `vorrat status`, metrics. Every computer counts once, at the first value that applies:

| `standing` | Meaning |
|---|---|
| `silent` | It has never sent a complete report, or has not been in contact for longer than *Settings › Computers* allows (14 days by default). Nothing can be said about it. |
| `failed` | At least one update approved for its group has failed. |
| `behind` | At least one approved update is needed, downloaded, waiting for a restart, or has not been checked. |
| `current` | Every update that is approved for its group and that it needs is installed. |

- Updates without an approval do not count, even if the computer needs them. `undecided` is the number of computers that need an update nobody has decided on for their group; they are counted at their standing as well. Show it next to the percentage.
- Computers in groups without any approval (`nothingApproved`) stand at `current` or `silent`, because nothing is demanded of them, but do not count as up to date in `percent`.
- An update approved after the last report of a computer does not count for three days: the computer has had no chance to learn about it. Without this rule, daily virus definitions would keep everything `behind`.
- `percent` is the share of `current` in **all** computers, rounded down. 100 means all. It is `null` without computers and as long as nothing is approved for any of them: there is nothing to measure yet.

## Standing

| Call | Permission | |
|---|---|---|
| `GET /reports/status` | `reports.view` or `computers.view` | now, in total and for every group |
| `GET /reports/trend?days=90` | `reports.view` or `computers.view` | one entry per day, oldest first, 1 to 366 days; the last one is now |
| `GET /reports/updates?group=` | `reports.view` | every approved update on the computers it is approved for, problems first |
| `GET /reports/computers?group=&standing=` | `reports.view` | every computer, problems first |
| `PUT /reports/reasons` | `computers.manage` | `{computerId, updateId?, text}` → `{reason}` |

```json
{ "generatedAt": "…",
  "total": { "computers": 120, "current": 102, "behind": 9, "failed": 5, "silent": 4, "undecided": 3, "nothingApproved": 0, "percent": 85 },
  "groups": [ { "group": { "id": "…", "name": "Test", "nameKey": "computers.group.test" }, "wave": "test", "approved": 25, "counts": { "computers": 6, "current": 4, "behind": 2, "failed": 0, "silent": 0, "undecided": 0, "nothingApproved": 0, "percent": 66 } } ],
  "attention": { "updatesToDecide": 5, "rolloutsPaused": 1, "computersUnassigned": 2 } }
```

- Trend: `{items: [{day: "2026-12-30", total: {…}, groups: [{id, name, nameKey, counts: {…}}]}]}`. The state of a day is recorded every hour, the last one stays, for 400 days. Days on which the server was off are missing. Groups that no longer exist keep their name.
- Updates: `{id, title, kb, severity, groups, approvedAt, installed, failed, open, unknown, notApplicable, percent}`. `open` covers needed, downloaded and waiting for a restart; `percent` leaves out computers the update does not apply to.
- Computers: `{id, name, group, standing, installed, open, failed, lastSeenAt, lastReportAt, reason}`.
- A reason says why something is open, for one update on a computer or, without `updateId`, for the whole computer. An empty `text` removes it. It stays until somebody removes it or the computer is deleted, and is shown only while something is open.

## Evidence

`GET /reports/evidence?group=<id>&from=2026-12-01&to=2026-12-31` with `reports.view`: everything a printed page needs to show who decided what, and what became of it. Days are inclusive, in the time zone of the server, at most 366.

```json
{ "generatedAt": "…", "generatedBy": "Anna Admin", "server": "Plant South", "timeZone": "Europe/Berlin",
  "group": { "id": "…", "name": "Filling 1", "nameKey": null }, "description": "…", "from": "2026-12-01", "to": "2026-12-31",
  "counts": { "computers": 18, "current": 16, "behind": 1, "failed": 1, "silent": 0, "undecided": 0, "nothingApproved": 0, "percent": 88 },
  "days": [ { "day": "2026-12-01", "total": { … }, "groups": [ … ] } ],
  "decisions": [ { "at": "…", "action": "install", "update": { "id": "…", "title": "…", "kb": "5990200", "expired": false }, "actor": { "id": "…", "name": "Frank", "kind": "user" }, "deadline": null, "rollout": { "id": "…", "name": "December" }, "comment": "…" } ],
  "updates": [ { "status": { "id": "…", "title": "…", "installed": 17, "failed": 1, … }, "approvedBy": { … }, "deadline": null, "comment": null, "installedInPeriod": 12 } ],
  "computers": [ { "id": "…", "name": "PC-01", "os": "…", "windowsVersion": "10.0.19044.6780", "standing": "current", "installedInPeriod": 3, "lastSeenAt": "…", "lastReportAt": "…" } ],
  "open": [ { "computer": { "id": "…", "name": "PC-03" }, "update": { … }, "state": "failed", "since": "…", "error": { "code": "0x800F0922", "text": "…" }, "reason": { "text": "…", "at": "…", "by": { … } } } ],
  "openTotal": 1, "signatures": ["created", "checked"] }
```

- `decisions`: everything decided in the period for this group or for all groups, oldest first, including what was withdrawn later. `action`: `install`, `detectOnly`, `declined` (always for all groups) or `withdrawn`; texts `reports.action.*`. Later waves of a rollout and rules are decisions of the server; `rollout` names the origin, and for a rule `actor.name` is its name.
- `updates`: approved up to the end of the period and still approved.
- **Results are those of now** (`generatedAt`), even if the period ended earlier: Windows reports only its present state. `days` shows how it was.
- `open`: at most 2,000, `openTotal` is the full number. `update: null` stands for a silent computer. The reason for the update is shown, otherwise the one for the computer.
- `signatures`: lines for signing, texts `reports.signature.*`.

## Files

`GET /reports/updates/export`, `/reports/computers/export` and `/reports/evidence/export` take the same parameters, plus `format` (`csv`, `xlsx`, `jsonl`) and `language`. The evidence has one row per computer and approved update that applies to it, without a limit, and one row for computers without any; creating it is recorded in the audit log.

## Metrics

`vorrat_computers{standing="current|behind|failed|silent"}`: numbers only, no names. `vorrat_computers_undecided`: computers that need an update nobody has decided on for their group.
