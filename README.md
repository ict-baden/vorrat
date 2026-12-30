<p align="center"><img src="docs/assets/logo.svg" width="88" alt=""></p>

<h1 align="center">Vorrat</h1>

<p align="center">Self-hosted update server for Windows computers in plants, laboratories and separated networks.<br>
Runs on Windows, Linux or in a container. Open source under the MIT licence.</p>

> **Not released yet.** Vorrat is being built. The server part exists and is tested against replicas of Microsoft's service and of a Windows computer; the pages for updates, computers and reports follow. [ARCHITEKTUR.md](ARCHITEKTUR.md) (German) describes where it is going.

Windows computers get their updates from Vorrat the way they get them from WSUS: a policy names the server, nothing is installed on the computers. One server fetches the updates in the office network, a second one hands them out in the plant network, and a signed package on a data carrier travels between them.

## Try it

```bash
vorrat --demo
```

starts a made-up plant with 120 computers and three months of history on `http://127.0.0.1:9330`, connects to nothing outside and leaves nothing behind. The console shows the accounts.

## What is there today

- **Updates:** sync with Microsoft, or signed packages on a data carrier for networks without a connection; search and details
- **Approvals** per group, rollouts in waves that stop on errors, automatic rules, maintenance windows
- **Computers** with the state of every update and errors explained in plain words
- **Reports:** how many computers are up to date, trend, evidence of who approved what and what became of it, as CSV and XLSX too
- **Command line** for sync, packages and monitoring
- Two separate addresses: the **management** for people with a browser and the **Windows access** for the computers. Neither answers the paths of the other.
- A certificate authority of its own for the Windows access, renewed automatically
- Local accounts, Active Directory, LDAP, Microsoft Entra ID and OpenID Connect; roles, API keys
- Audit log with a chain that shows changed and removed entries
- Alerts by mail and webhook, daily backup, health checks, Prometheus metrics
- SQLite or PostgreSQL; interface in English, German, Spanish, French and Chinese, light and dark

## Documentation

[Installation and configuration](docs/installation.md) · [Sign-in](docs/sign-in.md) · [Command line](docs/command-line.md) · [Backup](docs/backup.md) · [Data and privacy](docs/data-and-privacy.md) · [Limitations](docs/limitations.md) · API: [foundation](docs/api-foundation.md), [updates](docs/api-updates.md), [sync and files](docs/api-sync.md), [computers and approvals](docs/api-computers.md), [packages](docs/api-transfer.md), [reports](docs/api-reports.md) · [Error codes](docs/error-codes.md) · [Development](docs/development.md)

Questions and bugs: [SUPPORT.md](SUPPORT.md). Vulnerabilities: [SECURITY.md](SECURITY.md). Contributions: [CONTRIBUTING.md](CONTRIBUTING.md).

Windows and WSUS are trademarks of Microsoft Corporation. Vorrat is a product of [ICT Baden GmbH](https://ict-baden.de) and is not connected with Microsoft.
