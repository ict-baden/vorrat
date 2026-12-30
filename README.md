<p align="center">
  <img src="docs/assets/banner.png" alt="Vorrat – Windows updates, even without internet. The self-hosted update server for plants, laboratories and isolated networks, with rollouts in waves and maintenance windows." width="100%">
</p>

<p align="center">
  <a href="https://github.com/ict-baden/vorrat/releases/latest"><img alt="Download: current version" src="https://img.shields.io/github/v/release/ict-baden/vorrat?label=Download&logo=github&logoColor=white&color=2ea44f"></a>
  <img alt="Windows x64" src="https://img.shields.io/badge/Windows-x64-0078D4">
  <img alt="Linux x64 and arm64" src="https://img.shields.io/badge/Linux-x64%20%7C%20arm64-E95420?logo=linux&logoColor=white">
  <a href="docs/installation.md#container"><img alt="Container: ghcr.io/ict-baden/vorrat" src="https://img.shields.io/badge/Container-ghcr.io-2496ED?logo=docker&logoColor=white"></a>
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white">
  <img alt="User interface in English, German, Spanish, French and Chinese" src="https://img.shields.io/badge/UI-en%20%7C%20de%20%7C%20es%20%7C%20fr%20%7C%20zh--Hans-6B7280">
  <a href="LICENSE"><img alt="Licence: MIT" src="https://img.shields.io/badge/Licence-MIT-blue"></a>
  <a href="https://github.com/ict-baden/vorrat/actions/workflows/build.yml"><img alt="Build" src="https://github.com/ict-baden/vorrat/actions/workflows/build.yml/badge.svg"></a>
</p>

<p align="center">
  <b><a href="#install">Download</a></b>
  &nbsp;·&nbsp; <a href="#try-it-in-one-minute">Try it</a>
  &nbsp;·&nbsp; <a href="#how-it-works">How it works</a>
  &nbsp;·&nbsp; <a href="#connect-your-computers">Connect computers</a>
  &nbsp;·&nbsp; <a href="#documentation">Documentation</a>
  &nbsp;·&nbsp; <a href="#what-vorrat-does-not-do">Limits</a>
</p>

<br>

<p align="center">
  <b>Vorrat supplies the Windows computers in your plant, laboratory or office with updates, also where there is no internet.</b><br>
  It is for people who look after computers that must not restart at the wrong moment, even if IT is only a small part of their job.
</p>

<p align="center">
  <sub>It runs on your own server, on Windows, Linux or in a container. The computers need no extra program. No cloud, no editions, no licence key.</sub>
</p>

<!--
  DEMO VIDEO GOES HERE (same place as in the README of Setzerei).
  When docs/assets/vorrat-demo-en.mp4, vorrat-demo-de.mp4 and demo-preview.webp exist, put this in place of the picture below:

<p align="center">
  <a href="docs/assets/vorrat-demo-en.mp4"><img src="docs/assets/demo-preview.webp" alt="Short preview of the demo video: Vorrat in the browser, from a new update to the installed one" width="800"></a><br>
  <sub><a href="docs/assets/vorrat-demo-en.mp4"><b>Watch the demo video</b></a> &nbsp;·&nbsp; <a href="docs/assets/vorrat-demo-de.mp4">German version</a></sub>
</p>
-->
<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/overview-dark.png">
    <img alt="Overview: 102 of 120 computers are up to date. Below it, what needs somebody today, for example a paused rollout and five computers with errors, and a bar for every group." src="docs/assets/screenshots/overview-light.png" width="860">
  </picture><br>
  <sub>Are my computers up to date? The overview answers that first, and then says what needs you today.</sub>
</p>

## Try it in one minute

The demo shows a made-up plant with 120 computers and three months of history. It needs no installation, contacts nothing outside your computer and deletes its data at the end.

**Windows**, in PowerShell:

```powershell
Invoke-WebRequest https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-win-x64.zip -OutFile vorrat.zip
Expand-Archive vorrat.zip
.\vorrat\vorrat.exe --demo
```

**Linux:**

```bash
curl -fL https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-x64.tar.gz | tar -xz
./vorrat/vorrat --demo
```

Then open `http://127.0.0.1:9330`. The console shows the accounts and the password. The demo speaks the language of your system; `--language en`, `de`, `es`, `fr` or `zh-Hans` chooses another one.

## How it works

Windows already knows how to ask a server in your own network for updates. Vorrat is such a server, as WSUS is.

1. **The server fetches.** You choose your Windows versions and products. Vorrat gets the list from Microsoft and downloads the files of the updates you approve.
2. **You approve.** Nothing is installed without your decision. For what always comes the same way, such as virus definitions, you can let a rule decide.
3. **It goes out in waves.** First to a few test computers, then to a pilot group, then to everybody. If too many computers report errors, the rollout stops and asks you.
4. **The maintenance window counts.** Every group has its hours, and approved updates are offered only then. A large order or a stocktaking blocks them for a while.
5. **You have evidence.** Who approved what, and what became of it: one page per group and period, to print and sign.

<table>
  <tr>
    <td width="50%" align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/update-detail-dark.png">
        <img alt="One update: 64 computers still need it, 17 already have it, and three errors are explained in plain words." src="docs/assets/screenshots/update-detail-light.png" width="430">
      </picture>
    </td>
    <td width="50%" align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/rollout-dark.png">
        <img alt="A rollout as a path from Test over Pilot to Production. It is paused at Pilot because three computers report errors." src="docs/assets/screenshots/rollout-light.png" width="430">
      </picture>
    </td>
  </tr>
  <tr>
    <td valign="top"><b>Updates</b><br>
      Who needs it, who has it, and what went wrong. Error numbers come with an explanation and with what helps.</td>
    <td valign="top"><b>Rollouts in waves</b><br>
      Test, Pilot, Production. You see where an update is, and why it does not go on.</td>
  </tr>
  <tr>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/maintenance-windows-dark.png">
        <img alt="A group with its maintenance window drawn in a week. A sentence says that nothing is installed next Sunday because of a large order." src="docs/assets/screenshots/maintenance-windows-light.png" width="430">
      </picture>
    </td>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/evidence-dark.png">
        <img alt="Report for the group Laboratory: 11 of 14 computers up to date, the trend of the month and the open items with room for reasons." src="docs/assets/screenshots/evidence-light.png" width="430">
      </picture>
    </td>
  </tr>
  <tr>
    <td valign="top"><b>Maintenance windows</b><br>
      Drawn with the mouse in a week. One sentence says what happens at the next date.</td>
    <td valign="top"><b>Reports</b><br>
      Decisions, results and open items with their reasons, as a printed page, CSV or XLSX.</td>
  </tr>
</table>

### Networks without internet

One Vorrat server stands in the office network and fetches the updates. A second one stands in the plant network and hands them out. Between them, a signed package travels on a portable drive. The receiving server checks the signature and every file before it takes anything over. Set to packages only, it never connects to the outside.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/transfer-dark.png">
    <img alt="Transfer: a drawing shows the office network that fetches updates from Microsoft, the portable drive with the signed package, and the plant network whose computers are supplied from it." src="docs/assets/screenshots/transfer-light.png" width="760">
  </picture>
</p>

## Install

.NET is included everywhere. The recommended file sets up the service, too.

| System | Recommended | Without installation |
|---|---|---|
| **Windows** x64 | [vorrat-win-x64.msi](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-win-x64.msi) | [vorrat-win-x64.zip](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-win-x64.zip) |
| **Debian, Ubuntu** x64 | [vorrat-linux-x64.deb](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-x64.deb) | [vorrat-linux-x64.tar.gz](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-x64.tar.gz) |
| **Debian, Ubuntu** arm64 | [vorrat-linux-arm64.deb](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-arm64.deb) | [vorrat-linux-arm64.tar.gz](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-arm64.tar.gz) |
| **Fedora, RHEL** x64 | [vorrat-linux-x64.rpm](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-x64.rpm) | [vorrat-linux-x64.tar.gz](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-x64.tar.gz) |
| **Fedora, RHEL** arm64 | [vorrat-linux-arm64.rpm](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-arm64.rpm) | [vorrat-linux-arm64.tar.gz](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-arm64.tar.gz) |
| **Container** amd64, arm64 | `ghcr.io/ict-baden/vorrat:0.9` | |

```bash
docker run -d --name vorrat --restart unless-stopped -p 127.0.0.1:9330:9330 -p 8531:8531 \
  -v vorrat:/var/lib/ictbaden/vorrat ghcr.io/ict-baden/vorrat:0.9
docker logs vorrat        # shows the setup code
```

Afterwards open `http://127.0.0.1:9330` on the server. An assistant asks for the setup code and leads you to the first update. Where the code is, and everything else step by step: [Install in five minutes](docs/installation.md#install-in-five-minutes).

The files are not code-signed yet, so Windows may ask before the installation. [How to check a download](docs/installation.md#check-a-download).

## Connect your computers

There is no agent. The computers only need to know where to ask, and *Connect computers* prepares that for you: choose the address and the group, then take the PowerShell script, the registry file or the values for your group policy. The page shows each computer as soon as it reports for the first time.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/connect-dark.png">
    <img alt="Connect computers, last step: download the script, run one command on the computer, and the new computer LINE3-HMI01 appears as connected." src="docs/assets/screenshots/connect-light.png" width="760">
  </picture>
</p>

Start with one computer you can spare. What the server controls and what Windows decides by itself is described in [Access for Windows computers](docs/windows-access.md).

## What Vorrat does not do

- **No drivers**, and no updates with encrypted files, which includes some feature updates. No packages of your own, only updates from Microsoft.
- **No Windows 7 or 8.1.**
- **Tested with a real Windows 11 26H2.** Other versions speak the same protocol but were not tried. Please start with a few computers.
- **It cannot force Windows.** A maintenance window limits what the server offers. When a computer searches, installs and restarts is decided by Windows and its policy; Vorrat prepares the matching one.
- **It believes the computers.** Like WSUS, the access for Windows computers has no sign-in, and what a computer reports about itself cannot be verified.
- **Spanish, French and Chinese** have not been checked by native speakers yet.

The complete list: [Limitations](docs/limitations.md).

## Security

- **Two separate addresses.** People use the management, computers use the Windows access, and neither answers for the other. The management listens only on the server itself until you change that.
- **HTTPS for the computers** with a certificate the server issues and renews itself. Its certificate authority is valid only for the names you enter.
- **Updates stay as they are.** Vorrat never changes them. It checks every file against the checksums from Microsoft, and Windows checks the signature again.
- **Accounts with roles**, also from Active Directory, LDAP, Microsoft Entra ID or OpenID Connect, and an audit log that shows changed and removed entries.
- **Your data stays with you.** No telemetry, no account with us. [What is stored and where the server connects](docs/data-and-privacy.md)

Please report vulnerabilities privately: [SECURITY.md](SECURITY.md).

## Documentation

| Set up and run | For programs and the curious |
|---|---|
| [Installation and configuration](docs/installation.md) | [API foundation](docs/api-foundation.md) · [error codes](docs/error-codes.md) |
| [Access for Windows computers](docs/windows-access.md) | API: [updates](docs/api-updates.md) · [sync and files](docs/api-sync.md) |
| [Sign-in](docs/sign-in.md) | API: [computers and approvals](docs/api-computers.md) · [reports](docs/api-reports.md) |
| [Backup and restore](docs/backup.md) | API: [packages](docs/api-transfer.md) · [package format](docs/transfer-format.md) |
| [Command line](docs/command-line.md) | [Development](docs/development.md) · [contributing](CONTRIBUTING.md) |
| [Data and privacy](docs/data-and-privacy.md) | [Architecture](ARCHITEKTUR.md) (German) |
| [Limitations](docs/limitations.md) | [Changelog](CHANGELOG.md) |

A running server describes its API at `/api/v1/openapi.json`.

## Publisher and support

Vorrat is published by **ICT Baden GmbH** – free and open source software under the [MIT licence](LICENSE).

| | |
|---|---|
| Support | free via GitHub, guaranteed with a [support contract](SUPPORT.md) |
| Legal notice (Impressum) | [ict-baden.de/impressum](https://ict-baden.de/impressum/) |
| Data and privacy | [what the server stores and where it connects](docs/data-and-privacy.md) |
| Security | [SECURITY.md](SECURITY.md) |
| Third-party licences | [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) |

Vorrat is not a product of Microsoft and not affiliated with it; the updates come from Microsoft and its terms apply to them.

<sub>Microsoft, Windows, Windows Server, Active Directory and Entra are trademarks of the Microsoft group of companies. Other names are trademarks of their owners. They are used only to describe what Vorrat works with.</sub>

<br>

<p align="center">
  <img src="docs/assets/logo.svg" alt="" width="48"><br>
  <sub><b>Vorrat</b> · The update server for Windows computers · published by ICT Baden GmbH · <a href="https://ict-baden.de/impressum/">Impressum</a></sub>
</p>
