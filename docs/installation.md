# Installation and configuration

All commands: [command-line.md](command-line.md)

Contents: [Install in five minutes](#install-in-five-minutes) · [Where things are](#where-things-are) · [Requirements](#requirements) · [Two addresses](#two-addresses) · [Service](#service) · [Container](#container) · [Data folder](#data-folder) · [Configuration](#configuration) · [HTTPS](#https) · [Host names](#host-names) · [PostgreSQL](#postgresql) · [Monitoring](#monitoring) · [Updates](#updates) · [Removing](#removing) · [Check a download](#check-a-download) · [Forgotten password](#forgotten-password)

## Install in five minutes

Choose your system, then go on with [the first start](#first-start). All files are also on the page of the [latest release](https://github.com/ict-baden/vorrat/releases/latest); the addresses below always lead to the current version. .NET is included everywhere.

### Windows

1. Download [`vorrat-win-x64.msi`](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-win-x64.msi) and open it. It sets up the program, its service, an entry in the start menu and a firewall rule for the Windows computers (TCP 8531), which you can leave out.
2. Read the setup code in a PowerShell window that you opened with *Run as administrator*:

   ```powershell
   Get-Content "$env:ProgramData\ICT-Baden\Vorrat\einrichtungscode.txt"
   ```
3. Open *Vorrat* in the start menu.

The file is not code-signed yet. If Windows shows *Windows protected your PC*, [check the download](#check-a-download), then choose *More info* › *Run anyway*.

### Debian and Ubuntu

```bash
curl -fLO https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-x64.deb
sudo apt install ./vorrat-linux-x64.deb
sudo cat /var/lib/ictbaden/vorrat/einrichtungscode.txt        # the setup code
```

The service starts at once and with every start of the system. For ARM computers take `vorrat-linux-arm64.deb`.

### Fedora, RHEL and relatives

```bash
sudo dnf install https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-x64.rpm
sudo systemctl enable --now ictbaden-vorrat
sudo cat /var/lib/ictbaden/vorrat/einrichtungscode.txt        # the setup code
```

These systems never start a new service by themselves; the second line does it. For ARM computers take `vorrat-linux-arm64.rpm`.

### Container

```bash
docker run -d --name vorrat --restart unless-stopped -p 127.0.0.1:9330:9330 -p 8531:8531 \
  -v vorrat:/var/lib/ictbaden/vorrat ghcr.io/ict-baden/vorrat:1.0
docker logs vorrat        # shows the setup code
```

More about it, also with PostgreSQL: [Container](#container).

### Without installation

[`vorrat-win-x64.zip`](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-win-x64.zip), [`vorrat-linux-x64.tar.gz`](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-x64.tar.gz) and [`vorrat-linux-arm64.tar.gz`](https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-arm64.tar.gz) contain the program alone. Unpack one and start `vorrat` (on Linux `./vorrat`); the setup code appears in the console. To run it as a service, see [Service](#service).

To look around first, `vorrat --demo` starts with made-up data and leaves nothing behind.

### First start

Open `http://127.0.0.1:9330` on the server. The management answers only there until you [change its address](#configuration). If the server has no screen, take the address along through SSH and open it on your own computer:

```bash
ssh -L 9330:127.0.0.1:9330 <server>
```

The setup assistant asks for the setup code. It is in the file named above, on the console and in the log, and disappears after the setup.

The assistant creates the first administrator. Then it asks whether the server has internet access or stands in an isolated network, which products your computers use, and under which names they find the server; it issues the certificate for the [Windows access](#two-addresses) right there. Whoever stops halfway finds the rest under *First steps* on the overview. Without the assistant: `setup.adminUser` together with `setup.adminPasswordFile`, see [Configuration](#configuration).

Then create [users with roles](sign-in.md) and set up the [daily backup](backup.md). An account without a role sees nothing.

If a firewall runs on a Linux server, open the port for the Windows computers: `sudo ufw allow 8531/tcp`, or `sudo firewall-cmd --permanent --add-port=8531/tcp && sudo firewall-cmd --reload`.

## Where things are

| | Windows (MSI) | Linux (deb, rpm) |
|---|---|---|
| Program | `C:\Program Files\ICT Baden\Vorrat` | `/opt/ictbaden/vorrat`, command `vorrat` |
| Data, with logs and backups | `C:\ProgramData\ICT-Baden\Vorrat` | `/var/lib/ictbaden/vorrat` |
| Settings needed for the start | `vorrat.json` in the data folder | `/etc/ictbaden/vorrat/vorrat.env` (with examples), or `vorrat.json` in the data folder |
| Service | `ictbaden-vorrat`, displayed as *Vorrat* | `ictbaden-vorrat` |
| Restart | `Restart-Service ictbaden-vorrat` | `sudo systemctl restart ictbaden-vorrat` |
| Messages | folder `logs` in the data folder | `sudo journalctl -u ictbaden-vorrat` |

Only administrators and the service can open the data folder.

On Linux, run commands with `sudo vorrat …`, for example `sudo vorrat backup`. In the deb and rpm packages the command uses the settings from `/etc/ictbaden/vorrat/vorrat.env`, and what it creates in the data folder belongs to the service afterwards.

On Windows, open PowerShell as Administrator and use the full path. With a data folder of your own, add it to every command:

```powershell
& "C:\Program Files\ICT Baden\Vorrat\vorrat.exe" backup
& "C:\Program Files\ICT Baden\Vorrat\vorrat.exe" backup --data "D:\Vorrat"
```

**Many servers, or no questions:** `msiexec /i vorrat-win-x64.msi /qn` installs silently and never restarts Windows by itself. Further values go at the end of the line:

| Value | |
|---|---|
| `ADDLOCAL=Main` | without the firewall rule |
| `DATAFOLDER="D:\Vorrat"` | another data folder, without a backslash at the end. Only for the first installation; an update keeps it. For the update files alone, `contentFolder` in the [configuration](#configuration) is enough. |
| `INSTALLFOLDER="D:\Programs\Vorrat"` | another folder for the program; an update keeps it |
| `/l*v install.log` | write a log, if something goes wrong |

## Requirements

| System | |
|---|---|
| Windows | x64, Windows Server 2019 or Windows 10 (1809) or newer |
| Linux | x64 or arm64 with glibc 2.28 or newer and systemd. The packages are tested on Debian 13, Ubuntu 24.04, Fedora and CentOS Stream 10 (RHEL 10); they bring in what they need. For the archive, install `libicu` and `ca-certificates` yourself. |
| Container | see [below](#container) |

## Two addresses

Vorrat listens on two sides that have nothing in common:

| | Management | Windows access |
|---|---|---|
| For | people with a browser, the API, monitoring | Windows computers that fetch their updates |
| Setting | `urls` | `clientUrls` |
| Default | `http://127.0.0.1:9330` | `https://*:8531` as soon as there is a certificate, otherwise closed |
| Offers | interface, API, `/health`, `/metrics` | only what Windows Update asks for |

Neither side answers the paths of the other: the interface cannot be reached through port 8531, and no computer can fetch updates through port 9330. A firewall can therefore open 8531 for all computers and keep the management for a few.

**Certificate for the Windows access.** Windows accepts updates over HTTPS only from a server it trusts. The simplest way is the own certificate authority of Vorrat:

1. *Administration › Server › Access for Windows computers › Issue certificate*, or on the console `vorrat certificate client --name updates.example.com`. Enter every name and address the computers use, **also those you plan to use**: the authority is created for exactly these, see [below](#another-name-later).
2. Restart the server. It now listens on `https://*:8531`.
3. *Download certificate authority* (`vorrat-ca.crt`) and distribute it to the computers, for example by group policy: *Computer Configuration › Policies › Windows Settings › Security Settings › Public Key Policies › Trusted Root Certification Authorities*.

The authority is valid for 15 years, the certificate of the server for about 13 months; the server renews it by itself, without a restart and without anything to do on the computers. The private keys are encrypted with the master key and are part of the [backup](backup.md). If the computers already trust an authority of your own, use a certificate of that one instead: `clientHttps.certificate` and `clientHttps.key`.

**What the authority may do.** The computers trust it for everything, not only for updates. Vorrat therefore limits it when it is created: it is valid only for web servers with the names and addresses you entered (critical name constraints, RFC 5280) and for names below them, for example `a.updates.example.com`. Even somebody who gets the folder `windows-zugang` *and* the master key can only imitate this server towards the computers, not a bank or a sign-in page. Keep both safe nevertheless.

<a id="another-name-later"></a>
**Another name later.** The limit is part of the certificate the computers already have, and nobody can change it there. With the same authority you can use fewer names or names below the existing ones. For any other name or address Windows would refuse the certificate altogether, under the old names as well. Vorrat does not let it come to that: in the browser and on the console the answer is VOR-1043, and with a new entry in `clientHttps.names` the server does not start and says why. If you need the name:

1. Stop the server and move the folder `windows-zugang` out of the data folder.
2. Issue a certificate for all names, old and new, and restart. This creates a new authority.
3. Distribute the new `vorrat-ca.crt`. Until a computer has it, it gets no updates over HTTPS. Leave the old one in place until all have the new one, then remove it.

To avoid the gap, prefer a name to an address: a name such as `updates.example.com` can move to another server or address without touching the authority.

Plain HTTP on the usual port 8530 exists only if you ask for it: `"clientUrls": ["http://*:8530"]`. Windows still checks the signature of every update, but anybody in the network can see and disturb the traffic. `"clientUrls": ["none"]` keeps the access closed.

### Update files on another disk (Linux)

The service on Linux may write only to its own data folder. For a `contentFolder` elsewhere, give it access once, here for `/srv/updates`:

```bash
sudo groupadd --system vorrat-updates
sudo mkdir -p /srv/updates
sudo chgrp vorrat-updates /srv/updates
sudo chmod 2770 /srv/updates
sudo systemctl edit ictbaden-vorrat
```

In the editor, enter these lines, save, and restart the service with `sudo systemctl restart ictbaden-vorrat`:

```ini
[Unit]
RequiresMountsFor=/srv/updates

[Service]
Environment=VORRAT_CONTENT_FOLDER=/srv/updates
ReadWritePaths=/srv/updates
SupplementaryGroups=vorrat-updates
```

Without this the server starts, but downloads nothing and says in its log that the folder cannot be used. On Windows, the account `NT SERVICE\ictbaden-vorrat` needs the right to change the folder.

## Service

The MSI and the deb and rpm packages have already done this. With the zip or tar.gz, run as Administrator or root, from the folder where the program is going to stay, for example `C:\Program Files\Vorrat` or `/opt/ictbaden/vorrat`:

```bash
vorrat service install
```

On Windows the service runs under its own account `NT SERVICE\ictbaden-vorrat`, on Linux under a dynamic systemd user. With a data folder of your own on Linux, name the account that owns it: `vorrat service install --data /srv/vorrat --user updates`. `service uninstall` removes the service and keeps the data.

If you prefer to install the files yourself on Linux, use the unit from the package. It is the same definition for the fixed folder `/opt/ictbaden/vorrat`. Use either this unit or `service install`, not both.

```bash
sudo mkdir -p /opt/ictbaden
sudo tar -xzf vorrat-linux-x64.tar.gz -C /opt/ictbaden
sudo cp /opt/ictbaden/vorrat/ictbaden-vorrat.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now ictbaden-vorrat
sudo journalctl -u ictbaden-vorrat        # shows the setup code
```

The unit sets no limit for the start (`TimeoutStartSec=infinity`): after an update the server first backs up and converts the database, and with a large one that takes longer than the 90 seconds systemd usually allows.

Settings such as addresses go into `vorrat.json` in the data folder, into `/etc/ictbaden/vorrat/vorrat.env` (deb and rpm), or into the unit with `systemctl edit ictbaden-vorrat`:

```ini
[Service]
Environment=VORRAT_URLS=https://*:9443
```

## Container

The image `ghcr.io/ict-baden/vorrat` is based on Ubuntu 24.04 and exists for amd64 and arm64. The server runs without root (user 1654) and needs no writable file system besides its volume and `/tmp`.

```bash
docker run -d --name vorrat -p 127.0.0.1:9330:9330 -p 8531:8531 \
  -e VORRAT_CLIENT_HTTPS_NAMES=updates.example.com -v vorrat:/var/lib/ictbaden/vorrat ghcr.io/ict-baden/vorrat:1.0
docker logs vorrat        # shows the setup code
```

`1.0.0` is one version, `1.0` the newest correction of it, `latest` the newest version. To build it yourself, from the root of the repository: `docker build -f packaging/Dockerfile -t vorrat .`

[`packaging/compose.yaml`](../packaging/compose.yaml) is an example with PostgreSQL. It needs only this one file:

```bash
echo "VORRAT_DB_PASSWORD=$(openssl rand -hex 24)" > packaging/.env
echo "VORRAT_CLIENT_NAME=updates.example.com" >> packaging/.env
docker compose -f packaging/compose.yaml up -d
```

- The management listens on all addresses of the container with plain HTTP on port 9330. The examples publish the port on `127.0.0.1` only. For other computers put a [reverse proxy](#https) in front of it or configure a certificate; then also replace the health check of the image.
- The volume contains the master key `schluessel` even if the data is in PostgreSQL. Without it, stored secrets are lost. See [backup.md](backup.md).
- A folder of the host as volume has to belong to user 1654.
- After an update the server first backs up and converts the database, which can take minutes with a large one. Until then the container is `starting`, for up to an hour, and not `unhealthy`. An orchestrator with probes of its own needs the same patience (Kubernetes: a `startupProbe`).
- Commands run with `docker exec vorrat ./vorrat admin reset-password anna --generate`.

## Data folder

| System | Default |
|---|---|
| Windows | `%ProgramData%\ICT-Baden\Vorrat` |
| Linux | `/var/lib/ictbaden/vorrat` |

Another folder: `--data <folder>`, or `VORRAT_DATA` when you start the program yourself or in the container. A service gets its folder when it is set up (`DATAFOLDER` of the MSI, `service install --data`) and ignores `VORRAT_DATA`. The folder contains the SQLite database, the master key (`schluessel`), the certificate authority for the Windows access (`windows-zugang`), logs, backups and `vorrat.json`. With SQLite exactly one server may use a folder.

The update files are in `inhalt`, or in the folder named by `contentFolder`. Plan several hundred gigabytes for Windows 11 and Windows Server; a single cumulative update can have 14 GB, of which each computer loads only a part. The file `vorrat-inhalt.txt` marks the folder: if it is missing although there were update files already, for example because a disk is not mounted, the server stops downloading and shows a notice instead of filling the wrong disk. If the files are really lost, create the folder with an empty file of that name; the next check downloads them again. Backups do not contain the update files.

Only the account of the server and administrators may read the folder, because whoever can read it has every secret and whoever can write to it can make himself an administrator. The server therefore checks an existing folder at every start:

- Access for general groups such as *Users* or *Everyone* (Linux: group and others) is removed. The log names them. If they had access before, consider the master key and the passwords as known.
- A folder or database that belongs to somebody else is refused on Windows. If the content is in order, an administrator takes it over with the `icacls` command from the message; `service install` does so itself as long as the folder is empty. On Linux the server starts, but shows a notice.
- An open folder with files that are not from Vorrat is refused, so that no rights are changed there. Use an empty folder.
- Single accounts that somebody entered on purpose keep their access and appear in a notice.

## Configuration

Values come from `vorrat.json` in the data folder, then from environment variables, then from the command line; the later one wins. Unknown entries in the file stop the start, so that typing errors are noticed. Everything that is not needed to start the server is configured in the browser instead.

```json
{
  "urls": ["https://*:9443"],
  "https": { "certificate": "server.pem", "key": "server.key" },
  "clientHttps": { "names": ["updates.example.com"] },
  "database": { "kind": "postgresql", "connectionString": "Host=db;Database=vorrat;Username=vorrat;Password=…" }
}
```

| File | Environment | Default | Meaning |
|---|---|---|---|
| `urls` | `VORRAT_URLS` | `http://127.0.0.1:9330` | Addresses of the management, several separated by `;` |
| `clientUrls` | `VORRAT_CLIENT_URLS` | see [Two addresses](#two-addresses) | Addresses for the Windows computers; `none` for no access |
| `clientHttps.names` | `VORRAT_CLIENT_HTTPS_NAMES` | – | Names and addresses in a certificate Vorrat issues itself. Without this entry they are set in the browser. |
| `clientHttps.certificate` | `VORRAT_CLIENT_HTTPS_CERTIFICATE` | – | Certificate of your own for the Windows access, PFX or PEM |
| `clientHttps.key` | `VORRAT_CLIENT_HTTPS_KEY` | – | Private key for PEM |
| `clientHttps.password` | `VORRAT_CLIENT_HTTPS_PASSWORD` | – | Password of the certificate or key |
| `clientRequestsPerMinute` | `VORRAT_CLIENT_REQUESTS_PER_MINUTE` | 1200 | Requests one address may send to the Windows access per minute; 0 = no limit. Fifty requests for pieces of files count as one. Raise it if many computers reach the server through one address (NAT, proxy): the first search of a computer takes about 30 requests, each later one 3. Independent of this, one address may have 32 requests open at the same time, without files |
| `trustedProxies` | `VORRAT_TRUSTED_PROXIES` | – | Addresses of the reverse proxies whose `X-Forwarded-…` headers count, see [HTTPS](#https) |
| `proxyHops` | `VORRAT_PROXY_HOPS` | 1 | Number of trusted proxies a request passes one after the other |
| `allowedHosts` | `VORRAT_ALLOWED_HOSTS` | – | Further names of this server, see [Host names](#host-names) |
| `metrics` | `VORRAT_METRICS` | `true` | Offer `/metrics` |
| `maxRequestMegabytes` | `VORRAT_MAX_REQUEST_MEGABYTES` | 64 | Largest single request, 1 to 1024. Transfer packages are uploaded in pieces and can be much larger. |
| `contentFolder` | `VORRAT_CONTENT_FOLDER` | `inhalt` | Folder for the update files, relative to the data folder or a path of its own on a large disk ([on Linux the service needs access](#update-files-on-another-disk-linux)). Several nodes need the same folder. |
| `database.kind` | `VORRAT_DATABASE_KIND` | `sqlite` | `sqlite` or `postgresql` |
| `database.connectionString` | `VORRAT_DATABASE_CONNECTION_STRING` | – | PostgreSQL connection |
| `https.certificate` | `VORRAT_HTTPS_CERTIFICATE` | – | PFX or PEM file, relative to the data folder |
| `https.key` | `VORRAT_HTTPS_KEY` | – | Private key for PEM |
| `https.password` | `VORRAT_HTTPS_PASSWORD` | – | Password of the certificate or key |
| `https.hsts` | `VORRAT_HTTPS_HSTS` | `true` | Tell browsers to use only HTTPS for this name from now on |
| `log.level` | `VORRAT_LOG_LEVEL` | `information` | `trace`, `debug`, `information`, `warning`, `error` |
| `log.file` | `VORRAT_LOG_FILE` | `true` | Write log files |
| `log.retainDays` | `VORRAT_LOG_RETAIN_DAYS` | 30 | Days to keep log files |
| `log.maxFileMegabytes` | `VORRAT_LOG_MAX_FILE_MEGABYTES` | 20 | Size at which a new file begins |
| `log.eventLog` | `VORRAT_LOG_EVENT_LOG` | `false` | Also write warnings and errors to the Windows event log (*Windows Logs › Application*, source `ictbaden-vorrat`). The Windows service always does |
| `setup.code` | `VORRAT_SETUP_CODE` | random | Fixed setup code, at least 12 letters or digits |
| `setup.adminUser` | `VORRAT_SETUP_ADMIN_USER` | – | Set up without the assistant |
| `setup.adminPassword` | `VORRAT_SETUP_ADMIN_PASSWORD` | – | Its first password; has to be changed at the first sign-in |
| `setup.adminPasswordFile` | `VORRAT_SETUP_ADMIN_PASSWORD_FILE` | – | The same from a file (container secrets) |
| `setup.instanceName` | `VORRAT_SETUP_INSTANCE_NAME` | computer name | Name of the installation |
| – | `VORRAT_MASTER_KEY` | file `schluessel` | Key for stored secrets, 32 bytes in Base64. Deliberately not possible in the file. |

## HTTPS

As soon as other computers use the server, passwords should travel encrypted. This section is about the management; for the Windows computers see [Two addresses](#two-addresses).

- **Own certificate:** set `https.certificate` (and `https.key`) and use an `https://` address. A renewed file is picked up while the server runs. If you put the file into the data folder before the first start, close the folder for other accounts first (Linux: `chmod 700`); the server refuses an open folder with foreign files.
- **Self-signed:** `vorrat certificate create --name updates.example.com` writes `zertifikat.pfx` into the data folder. It is used automatically when no other certificate is configured. Browsers show a warning until the certificate is trusted.
- **Reverse proxy:** let the proxy handle HTTPS, enter its address in `trustedProxies` and make it send `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host`. For `/api/v1/events` buffering must be off.

Every computer in `trustedProxies` can claim any address for its requests. Enter the single addresses of the proxies, not a network that also contains users: otherwise they can get around the allowed networks of API clients and the limits for wrong passwords. The proxy has to *append* the address of its caller to `X-Forwarded-For` or replace the header (both are common defaults). With several proxies in a row, list all of them and set `proxyHops` to their number.

Over HTTPS the server sends `Strict-Transport-Security` for half a year. Browsers then refuse plain HTTP **for the whole host name, on every port**. If another service with plain HTTP runs under the same name, give Vorrat its own name or set `https.hsts` to `false`.

## Host names

The server only answers requests for names that belong to it. Otherwise a foreign website could point its own name to the address of your server and use it from the browser of a visitor. These names are always accepted: IP addresses, `localhost`, the name of the computer with and without its domain, names in `urls`, and the public address from the settings. Others, for example an alias in the DNS or the service name inside a container network that Prometheus uses, belong in `allowedHosts`:

```json
{ "allowedHosts": ["updates.example.com", "*.plant.example.com", "vorrat"] }
```

Otherwise the answer is 400 with the code VOR-1019.

## PostgreSQL

Create an empty database and an account that owns it, then set the connection. The tables are created at the first start. Several servers can share one PostgreSQL database; all of them need the same master key (`VORRAT_MASTER_KEY`, or a copy of the file `schluessel`). They also need the same folder `windows-zugang`: issue the certificate on one of them and copy the folder to the others, otherwise every server has an authority of its own. Choose the collation of the database according to the preferred order of names in lists.

The database has to know letters beyond ASCII: names differing only in upper and lower case (“Ärzte”, “ÄRZTE”) are the same name for Vorrat, and the search ignores case. With `LC_CTYPE` `C` from the operating system this fails for umlauts and accents; the server then shows a notice. Create the database with ICU, for example:

```sql
CREATE DATABASE vorrat OWNER vorrat TEMPLATE template0 LOCALE_PROVIDER icu ICU_LOCALE 'und';
```

## Monitoring

| Address | Answer |
|---|---|
| `/health/live` | 200 as long as the program runs |
| `/health/ready` | 200 if the database answers, otherwise 503 |
| `/metrics` | Prometheus text; from the same computer, or with an API client that has the permission |

`vorrat status` checks server, computers, sync and notices in one call and tells the result by its [exit code](command-line.md#vorrat-status), as text or JSON.

**Behind a reverse proxy on the same computer** every request reaches Vorrat from `127.0.0.1`. It recognises requests from outside by the headers `X-Forwarded-For`, `Forwarded` or `Via`. Make sure the proxy sends one of them, as described under [HTTPS](#https), or do not pass `/metrics` on at all; otherwise the figures (numbers and the version of the server, no names or contents) are open to everybody who reaches the proxy. `VORRAT_METRICS=false` switches them off.

## Connections the server opens

**Microsoft**, unless the server is set to packages only under *Settings › Connection to Microsoft*. It begins when somebody starts the first sync. A firewall or proxy has to allow:

| Host | Port | For |
|---|---|---|
| `sws.update.microsoft.com` | 443 | list and description of the updates |
| `*.windowsupdate.com`, `*.update.microsoft.com`, `*.delivery.mp.microsoft.com` | 80, 443 | update files; every file is compared with SHA-1 and SHA-256 from the description |

A proxy that opens encrypted connections needs an exception for `sws.update.microsoft.com`.

**Others:** Vorrat connects to mail servers, sign-in services and webhook targets. All these addresses are entered by people with the matching right. **Addresses in your own network and `127.0.0.1` are allowed**, because such systems are there. So whoever may manage webhooks can make the server send a signed `POST` to any computer and port it reaches; its answer is not shown and redirects are not followed. Give this right only to people who may do that, and restrict the outgoing connections of the server with a firewall if other sensitive services run beside it.

## If the server breaks down

Some errors end the whole program, for example a file that exhausts its memory. The service or container then starts again. So that the same work does not take it down again and again, Vorrat notes the beginning and the end of work that reads foreign content, and of scheduled tasks. What was interrupted twice this way is refused with VOR-7022, and everything else goes on; a scheduled task pauses for six hours.

The note applies to the version of the server that broke down. After an update the content is tried again. The log names the work that was refused. Please [report](../SECURITY.md) such a case, because one file should never be able to stop the server.

## Updates

Make a [backup](backup.md) first: `vorrat backup` works while the server runs. Then install the new version over the old one. Data, settings and changes to the service stay.

| | |
|---|---|
| Windows | open the new `vorrat-win-x64.msi`, or `msiexec /i vorrat-win-x64.msi /qn` |
| Debian, Ubuntu | download the new file, then `sudo apt install ./vorrat-linux-x64.deb` |
| Fedora, RHEL | `sudo dnf install https://github.com/ict-baden/vorrat/releases/latest/download/vorrat-linux-x64.rpm` |
| Container | pull the new image and create the container again with the same volume |
| Archive | stop the server, replace all files of the program, start it again |

The service restarts by itself, except with the archive. At the first start of a new version the server adapts the database, which can take minutes with a large one; do not interrupt it. A server that is older than its database refuses to start, so there is no way back without the backup. With several servers, stop all of them first.

There is no package source that updates itself: `apt upgrade` and `dnf upgrade` do not find new versions. *Watch* › *Custom* › *Releases* on GitHub tells you about them.

**From the archive to a package:** run `vorrat service uninstall` with the old program, then install the package. It uses the data in the default folder. On Windows, name another data folder with `DATAFOLDER`.

## Removing

Removing the program keeps the data folder, so that a later installation goes on where you stopped.

| | Remove | Delete the data too |
|---|---|---|
| Windows | *Settings › Apps*, or `msiexec /x vorrat-win-x64.msi /qn` | then delete `C:\ProgramData\ICT-Baden\Vorrat` |
| Debian, Ubuntu | `sudo apt remove ictbaden-vorrat` | `sudo apt purge ictbaden-vorrat` |
| Fedora, RHEL | `sudo dnf remove ictbaden-vorrat` | then `sudo rm -r /var/lib/private/ictbaden/vorrat /var/lib/ictbaden/vorrat` |
| Container | `docker rm -f vorrat` | `docker volume rm vorrat` |
| Archive | `vorrat service uninstall`, then delete the program | then delete the data folder |

Deleted data cannot be brought back, including the master key and the certificate authority your computers trust. `purge` also deletes `/etc/ictbaden/vorrat`; `dnf remove` keeps a changed `vorrat.env` as `vorrat.env.rpmsave`. Update files in a folder of their own (`contentFolder`) stay in every case.

Afterwards, take the policy with the address of this server from the Windows computers. Otherwise they get no updates at all.

## Check a download

`SHA256SUMS.txt` in every release contains the checksums of all files. On Linux, in the folder with the download:

```bash
curl -fLO https://github.com/ict-baden/vorrat/releases/latest/download/SHA256SUMS.txt
sha256sum --check --ignore-missing SHA256SUMS.txt
```

On Windows, compare the output of `Get-FileHash vorrat-win-x64.msi` with the line in that file.

The [GitHub CLI](https://cli.github.com/) proves in addition that a file was built from this source, on any system:

```bash
gh attestation verify vorrat-linux-x64.deb -R ict-baden/vorrat
```

`vorrat-sbom.cdx.json` lists all parts of the packages (CycloneDX).

## Forgotten password

```bash
vorrat admin reset-password anna --generate
```

This also lifts a lock and works while the server runs. `--make-administrator` gives the account the administrator role.
