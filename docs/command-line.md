# Command line

One program is both the server and its commands. `vorrat --help` shows all of them; this page describes those for updates and monitoring. For the others see [installation](installation.md), [forgotten password](installation.md#forgotten-password) and [backup](backup.md).

Commands work on the data folder directly. Run them on the server, as the account of the service or as administrator (Linux: `sudo -u <account>` or `docker exec vorrat ./vorrat …`), and name the folder with `--data` if it is not the default one. Whoever can do this has every right on the server; what the commands change appears in the audit log as *Konsole*.

The help is in English. Results and errors are in German at present, apart from the first lines of the demo; scripts should use the exit codes and `status --json`.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Done. `status`: everything is fine. |
| 1 | Failed. The reason is on the error output, with its [code](error-codes.md) if there is one. |
| 2 | Wrong call: unknown command, unknown option or a missing value. |
| 3 | `status` only: something needs attention. |
| 4 | `status` only: serious problem, or the server is not running. |

`Ctrl+C` in `sync`, `export` and `import` cancels the work properly and ends with 1.

## vorrat --demo

```bash
vorrat --demo [--language <code>] [--urls <address>] [--data <folder>]
```

Starts a server with a made-up plant at `http://127.0.0.1:9330` and shows the accounts and their password. It listens only on this computer, contacts nothing outside, ignores the settings of an installed server and deletes its data at the end (`Ctrl+C`), unless you name a folder with `--data`.

| Option | |
|---|---|
| `--language <code>` | language of the made-up names, remarks and of the server: `en`, `de`, `es`, `fr` or `zh-Hans`. By default the language of the system, or English if it is none of these. The interface itself follows the browser, as always. |

## vorrat sync

```bash
vorrat sync [--categories] [--no-wait]
```

Asks the running server to fetch new updates from Microsoft and waits until the run has ended. The server does the work, and it also downloads the files of approved updates afterwards; without a running server the command fails.

| Option | |
|---|---|
| `--categories` | only products, classifications and rules, the first step on a new server |
| `--no-wait` | return as soon as the run has been requested |

The command fails if the server is set to packages only (VOR-2502), nothing is selected (VOR-2503) or another run is going on (VOR-2501).

## vorrat export

```bash
vorrat export <folder> [--peer <name>] [--missing] [--approvals] [--part-size <MB>]
```

Writes a signed [transfer package](transfer-format.md) with all approved updates into a new subfolder of `<folder>`, for example on a USB drive. Works with and without a running server. The folder does not have to be in *Settings › Folders for packages*; that list protects against requests from the network, not against the console.

| Option | |
|---|---|
| `--peer <name>` | the server that receives the package, by name or fingerprint. It has to be known here: add its key file or inventory first. |
| `--missing` | only what the receiver does not have yet, according to its inventory and the packages created for it since. Needs `--peer`. |
| `--approvals` | take the approvals along, and everything that is declined |
| `--part-size <MB>` | split into files of this size. On FAT32 packages are cut below 4 GiB without asking. |

## vorrat import

```bash
vorrat import <file or folder> [--trust <fingerprint>] [--check]
```

Shows what the package contains and who sent it, verifies everything and takes it over. If anything is wrong, nothing changes. Works with and without a running server.

| Option | |
|---|---|
| `--trust <fingerprint>` | confirms a sender that is not known yet. Compare the fingerprint with the one shown on the other server first (*Transfer*, or at the end of `vorrat export`). Spaces do not matter. |
| `--check` | stop after the overview. The end is 0 if the package can be imported. The checksums of the files are only checked by the import itself. |

For the first package of a sender, `import` without `--trust` ends with 1 and shows its fingerprint.

## vorrat status

```bash
vorrat status [--json]
```

For monitoring systems and scheduled jobs. It reads the database and does not need a running server, but reports 4 if there is none.

| Result | When |
|---|---|
| 0 | none of the following |
| 3 | a warning is shown in the interface, the last sync failed, or a rollout has stopped by itself |
| 4 | the server is not running, or a critical notice is shown |

Computers that lack updates or have errors do not change the result: some always do, and the numbers are in the output. Notices about the certificates of the server are only known to the running server and do not appear here; look at them in the interface.

```json
{ "state": "attention",
  "server": { "running": true, "version": "0.9.0" },
  "computers": { "computers": 120, "current": 102, "behind": 9, "failed": 5, "silent": 4, "undecided": 3, "nothingApproved": 0, "percent": 85 },
  "attention": { "updatesToDecide": 5, "rolloutsPaused": 1, "computersUnassigned": 2 },
  "sync": { "mode": "online", "lastSuccessAt": "2026-12-30T02:02:11.000Z", "nextAt": "2026-12-31T02:00:00.000Z", "failed": false, "error": null },
  "rolloutsStopped": ["December"],
  "notices": [ { "id": "disk.low", "severity": "warning", "text": "…" } ] }
```

`state` is `ok`, `attention` or `critical`. The texts of the notices are English with `--json`. What `current`, `behind`, `failed` and `silent` mean is described in [api-reports.md](api-reports.md#when-is-a-computer-up-to-date).

A check for Nagios, Icinga or Checkmk maps 3 to *warning* and 1, 2 and 4 to *critical*.
