# Limitations

What is missing or different than you might expect.

## What Vorrat does not do

- **No drivers**, and no updates with encrypted files, which includes some feature updates.
- **No packages of your own.** Vorrat distributes updates from Microsoft, unchanged, and nothing else.
- **No Windows 7 or 8.1.** They would need files to update their own Windows Update first.
- **One version of Windows tried.** Searching, approving, downloading, installing and reporting were tried with a real Windows 11 26H2. Other versions speak the same protocol but were not tried, see [windows-access.md](windows-access.md#tried-with-a-real-computer). Start with a few computers.

## Operation

- **SQLite is for one server.** A second server on the same data folder refuses to start. Several servers need PostgreSQL, the same master key and the same folder `windows-zugang`.
- **PostgreSQL** is tested with version 18.
- **Linux** needs glibc 2.28 or newer; tested on Debian 13, Ubuntu 24.04, Fedora 45 and CentOS Stream 10. Alpine Linux (musl) does not work.
- **Order of names:** SQLite sorts names by code point, so “Ä” comes after “Z”. PostgreSQL uses the collation of the database.
- **Packages** for Windows are not code-signed, so Windows may ask before the first start. The deb and rpm packages carry no signature of their own, and there is no apt or dnf repository: an update means installing the newer file.
- **Updates:** permissions that are new in a version are given automatically to the administrator role only. Other roles, including the built-in ones, have to be extended by hand.
- **Audit log:** the chain shows changed, missing and removed entries, and its end is sealed with the master key. Somebody who can only write to the database cannot shorten or recalculate it unnoticed. Somebody who has the database *and* the master key can. If that matters, note the last number and its check value outside the server (they appear when the log is verified and in the server log at every start) or export the log regularly.
- **Wrong passwords** make the address wait, not the account. An attacker with many addresses gets the configured number of attempts from each of them; choose the password rules accordingly.
- **Unencrypted access** to the management from other computers is possible if you configure it. The interface then shows a permanent warning.

## Sync and update files

- **Drivers** cannot be selected. Updates with encrypted files, for example some feature updates, appear in the catalogue but cannot be distributed.
- **`vorrat sync`** needs a running server; without one, use the schedule after the next start.
- **New addresses:** if Microsoft moves a file without publishing a new revision of the update, the download keeps failing with VOR-3004 until a new revision arrives.
- **Without a network** the server keeps the files of all updates nobody has decided on, so that a late decision and the next package still work. Decline what you do not need to get the space back.
- **The sync** is tested against a replica of the service from Microsoft; the tests never contact the service itself.
- **Bandwidth and hours** apply to the update files from Microsoft, not to the sync itself and not to what Windows computers load from this server.

## Windows access

- **There is no sign-in**, as with WSUS: whoever reaches the port can ask for updates. Limits per address, for the size and number of requests and for the time keep single computers from disturbing the others; many addresses together still can. Restrict the port with a firewall if the network is not yours.
- **Reports are not verified.** A computer says itself what it has installed, and nobody can check it. If the policy of the computers decides about their group (*Settings › Computers*), computers that join a wave after it has begun do not count for it until somebody assigns them. A device that joined earlier, or that uses the id of a known computer, does count. In a network you do not trust, let people assign the groups and start the next wave by hand.
- **Updates for other versions of Windows:** Windows calls them installed; the server recognises that from their rules and shows them as not applicable. For some replaced cumulative updates up to the middle of 2024 the rules do not say enough, see [windows-access.md](windows-access.md#what-a-computer-reports).
- **New computers:** a fifth of the hourly limit per address. If many new computers come through one address (NAT, proxy), raise the limit while you connect them.
- **The addresses open at the start.** After issuing the first certificate the server has to be restarted once. Renewals need no restart.
- **The certificate authority cannot be replaced** in the browser, and it is valid only for the names it was created with. For another name see [installation.md](installation.md#another-name-later); every computer then needs the new authority.
- **Drivers** and updates with encrypted files (feature updates) are never offered to computers.
- **Pausing a rollout stops new offers, not installations already offered.** Windows does not ask the server again before it installs. A computer that already has the offer learns of the pause with its next search and can still install until then.
- **A maintenance window limits what the server offers, not what Windows does.** Installing and restarting inside the window depend on the policy of the computers, and after a change of the window they need a new one. Some computers miss maintenance windows shorter than three hours. [What the server controls and what Windows decides](windows-access.md#maintenance-windows).
- **Some points are not confirmed with a real computer**, for example what Windows does after a maintenance window it missed. They are listed in [windows-access.md](windows-access.md#not-yet-confirmed-with-a-real-computer). The automatic tests use a replica of the client of Windows 11 26H2.

## Sign-in and data

- **LDAP:** Vorrat brings its own client. Sign-in with Kerberos or NTLM (single sign-on), references to other servers (referrals) and client certificates are not supported. In a forest with several domains, create one sign-in service per domain.
- **OpenID Connect:** there is no synchronisation and no sign-out triggered by the provider. If somebody is locked there, existing sessions here end after the times in the settings.
- **Tested** against test servers of our own that speak LDAP and OpenID Connect, not against every product. *Test* and *Try sign-in* show at once whether yours works.

## Reports

- **Results are always those of now.** Windows reports only its present state, so evidence for a past period shows the decisions and the daily figures of that time, but the state of every update today.
- **Every person with the right to see reports sees all groups.** Rights per group do not exist.
- Dates of installation are those of the report to this server. What a computer had installed before it reported for the first time is not counted as installed in the period.

## Demo

- **There are no update files.** They exist only as entries in the database, so creating a package shows the estimate and then ends with VOR-6009, and Windows computers get no files from the demo.
- **The invented names have one language**, chosen at the start with `--language`. Switching the interface to another one translates the pages, not the groups, rules and notes. People have the same names everywhere, and all times are those of Berlin.
- **It connects to nothing outside the computer.** A sync is refused, and mail servers, webhooks and sign-in services work only on `127.0.0.1`.

## Alerts

- **Mails and webhooks** are delivered at least once: if the server stops at the wrong moment, a message can arrive twice. Every webhook call carries its own id for that case.
- **Free space** is checked once a minute, on the disk with the data folder.

## User interface

- The translations into Spanish, French and Chinese have not been checked by native speakers. The help of the command line is English; its results and the log are German. Only the demo starts with a few lines in its own language.
- The interface is tested with current versions of Chrome and Edge. Firefox and Safari should work, but are not part of the tests.
- After the first certificate has been issued in the setup assistant, somebody has to restart the service by hand; the last page of the assistant shows the command.
- Uploading a package goes on after an interruption as long as the page stays open. After a reload the files have to be chosen again and are uploaded from the beginning.
- Addresses inside the interface (`#/benutzer/…`) are German in every language, so that links work for everybody.
