# Changelog

All notable changes to Vorrat are documented here. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), versions: [SemVer](https://semver.org/).

## [Unreleased]

### Fixed

- **Linux, from the tar.gz archive:** after `sudo ./vorrat certificate client` or `restore` the service could not read the new files, and after `sudo ./vorrat backup` it could not write backups of its own. The commands now leave everything in the data folder to the account of the service. The deb and rpm packages already did this.
- **Linux:** `service install --user` now creates the data folder for the named account, and refuses an account that does not exist.

## [1.0.0] - 2026-12-30

The first public version of Vorrat, the self-hosted update server for Windows computers in plants, laboratories and isolated networks. The computers fetch their updates from it as they would from WSUS; nothing is installed on them. It runs on Windows, Linux or in a container, with SQLite or PostgreSQL.

To look around first, start `vorrat --demo`: a made-up plant with 120 computers and three months of history, in your language. It connects to nothing outside your computer.

### Updates and approvals

- **Overview** that answers one question first: are my computers up to date? Below it stands what needs somebody today.
- **Updates from Microsoft** for the products and kinds you choose, on a schedule, with search by text, KB number, product, severity and date. Only the files of approved updates are downloaded, and every file is checked.
- **Approve** for single groups or all, with deadline and comment, or decline. Nothing is installed without a decision.
- **Rollouts in waves:** Test, Pilot, Production. The next wave begins by hand or by itself, and a rollout stops when too many computers report errors.
- **Rules** decide by product, kind and severity about updates that always come the same way, for example virus definitions. A preview shows what a rule would do.
- **Maintenance windows** per group, drawn in a week, and blackout periods for a large order or a stocktaking. One sentence says what happens at the next date. The matching policy for the computers is prepared for you: [what the server controls and what Windows decides](docs/windows-access.md#maintenance-windows).

### Computers

- **Connect computers** with a PowerShell script, a registry file or group policy. The page shows each computer as soon as it reports.
- **State of every update on every computer**, with errors explained in plain words and advice on what helps.
- **Groups** by hand or by the policy of the computers. Cloned computers with the same id are recognised, and computers that no longer report can be cleaned up automatically.
- **Honest figures:** Windows also reports updates as installed that are meant for another version of Windows. Vorrat recognises them and shows them as not applicable ([details](docs/windows-access.md#what-a-computer-reports)).

### Networks without internet

- **Signed packages** carry updates, and approvals if you wish, on a portable drive to a second server that never connects to the outside. Everything is checked before anything is taken over.
- Packages can be split for FAT32 drives and contain only what the receiver is missing. The [format](docs/transfer-format.md) is open and can be checked with common tools.
- Made for places without a time server and without help nearby: a clock that was wrong or a full disk does not bring the server out of step.

### Reports

- **Evidence** for a group and a period: decisions, results and open items with their reasons, as a page to print and sign, as CSV and XLSX.
- **Trend** of the last 90 days, in total and for every group.

### Security and operation

- **Two separate addresses**, one for people and one for Windows computers. Neither answers for the other, and the management listens only on the server itself until you change that.
- **HTTPS for the computers** with a certificate authority of the server's own, valid only for the names you enter. The certificate renews itself.
- **Sign-in** with accounts on the server, Active Directory, LDAP, Microsoft Entra ID or OpenID Connect; roles, keys for programs, and an audit log that shows changed and removed entries.
- **Installation** as MSI for Windows, deb and rpm for Linux, archive or container ([Install in five minutes](docs/installation.md#install-in-five-minutes)).
- Daily backup, alerts by mail and webhook, health checks, Prometheus metrics, a complete API, and a [command line](docs/command-line.md) for sync, packages and monitoring.
- Interface in English, German, Spanish, French and Chinese, light and dark.

### Good to know

- Tested with a real Windows 11 26H2. Other versions of Windows speak the same protocol but were not tried. Please start with a few computers.
- There are no drivers and no updates with encrypted files, which includes some feature updates. Windows 7 and 8.1 are not supported.
- The complete list is in [Limitations](docs/limitations.md).

[Unreleased]: https://github.com/ict-baden/vorrat/compare/v1.0.0...HEAD
[1.0.0]: https://github.com/ict-baden/vorrat/releases/tag/v1.0.0
