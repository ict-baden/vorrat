# Access for Windows computers

Windows Update talks to Vorrat as it does to WSUS (MS-WUSP). This page explains what a computer gets, how the server reacts to errors and what can be watched. How to open the addresses is in [installation.md](installation.md).

| Address | Purpose |
|---|---|
| `/ClientWebService/client.asmx` | settings, cookie, registration, search, details, addresses of files |
| `/SimpleAuthWebService/SimpleAuth.asmx` | first contact: id, name and target group of the computer |
| `/ReportingWebService/ReportingWebService.asmx` | reports |
| `/Content/…` | update files |

## What a computer gets

The server calculates one plan per group and keeps it until the catalogue, the approvals, the files, the selection of products or a maintenance window changes.

| Update | Action |
|---|---|
| approved, window open, all files present | `Install`, with the deadline if it falls before the end of the window |
| approved, but outside the window, in a paused rollout, or files missing | `PreDeploymentCheck`: not offered, only checked |
| no decision, and its product and classification are still synchronised | `PreDeploymentCheck` |
| declined, withdrawn by Microsoft, replaced without an approval of its own | nothing; a computer that knows it is told to forget it. A successor that is declined or a preview replaces nothing |
| parts of a bundle | `Bundle`, only for computers the bundle is meant for |
| products, classifications, rules and other prerequisites | `Evaluate` |

A computer gets one revision per update. If two bundles name different revisions of the same part, the approved bundle gets the revision it names and the other bundle is left out. If both are approved, the newer one wins; the older one stays *not reported* in the reports, and the log names it.

The search runs in stages: entries without prerequisites, entries others depend on, single updates and parts, bundles. A stage begins when the computer knows the previous one. An answer ends at 200 entries or 4 MB (settings, *Access for Windows computers*). With one month of Windows 10, 11, Server and Defender metadata, 600 entries, the first search took 6 to 9 answers.

The cookie of a computer carries the state of the approvals it has seen. If they are different now, it gets exactly the differences, or all approvals it knows if the server no longer remembers that state.

Addresses of files use the scheme, name and port with which the computer reached the server.

## What a computer reports

After a search Windows sends the state of all updates it was asked about (event 156), and single events for downloads and installations. The server asks for reports within 1 to 5 minutes (settings, *Access for Windows computers*); a real computer took between 1 and 15 minutes. Give a state that long before you look for a fault.

**“Installed” does not mean what it says.** Windows calls a cumulative update installed as soon as its own version is higher, even if the update is made for another version of Windows. A Windows 11 26H2 reported the updates for 22H2, 23H2, 24H2 and 25H2 as installed, those for .NET as well. The server therefore judges such reports itself:

- With every update it reads from the rule `IsInstallable` for which builds of Windows the update can be meant. Only conditions on the version of Windows can be decided on the server; all others (files, registry, edition) count as open. What remains possible in any case is not excluded.
- A bundle can fit wherever one of its parts can.
- If a computer calls an update installed that cannot be meant for its build, the state is **not applicable**. This happens when the report is stored, so lists, percentages, rollouts and evidence agree.
- If a computer says it needs, has downloaded or failed to install an update, that stands.
- The build is the one the computer names with every search (`OSVersion`), otherwise the one it registered with. `LCUVer` is not suitable: 24H2, 25H2 and 26H2 share their cumulative updates, and a computer with build 26300 names 26100 there. The revision behind the build does not count, because an update raises it itself.
- After a feature update of Windows, the next complete report is judged by the new build.
- Feature updates themselves (*Upgrades*) are exempt: once installed, the computer no longer has the version they were made for.

Not everything can be recognised. Some cumulative updates for 22H2, 23H2 and 24H2 up to the middle of 2024 name no upper limit in their rules, so a newer Windows still shows them as installed. All of them have been replaced; they matter only if one is still approved.

What a computer is sent does not depend on this. Windows checks the rules itself, and an update wrongly held back would be noticed by nobody.

## Maintenance windows

There is no agent on the computers, so a maintenance window is shared work. **The server decides what it offers and when. Windows decides when it searches, installs and restarts**, according to its policy.

| | Decided by |
|---|---|
| An approved update is offered only while the window is open | server |
| When the computer asks | Windows: policy *Automatic Updates detection frequency*. Without it every 17 to 22 hours, so most computers would miss a short window |
| When it installs what it was offered | Windows: day and hour in *Configure Automatic Updates*. It does not ask the server again |
| When it restarts | Windows: by default outside the active hours, and later if somebody is signed in |
| That an offer has ended | the computer learns it with its next search |

*Connect computers* therefore derives the policy from the windows of the group:

- **Search** every 1 to 4 hours, a quarter of the shortest window. Windows subtracts up to a fifth from the interval.
- **Install** at an hour inside the window that leaves time to search and one hour to download before it, and at least one hour after it. Day and hour are those of the clock of the computer. The policy knows only one hour and one day (or every day), so of several windows at different times some may stay unused; the assistant says so.
- **No automatic maintenance**, because it would replace day and hour by a time Windows chooses.
- **Restart 15 minutes after installing**, even if somebody is signed in: otherwise the restart would come at some time after the window. Work that has not been saved is lost. Active hours have no effect together with this policy.
- **No making up:** a computer that was off does not install when it is switched on, but at the next scheduled time.

What remains:

- **A window needs at least three hours:** one to search, one to download, one to install and restart. In a shorter one some computers miss their turn. Large updates and slow computers need more.
- **Computers have to be on** during the window and reach the server.
- **What has begun finishes**, even after the end of the window.
- **Changed windows need changed policies.** The server cannot reach the computers. Create the files again and distribute them; until then the computers install at the old hour whatever they were offered inside the window.
- **An offer outlives the window until the next search.** With a policy that installs at another time, a computer that searched in the window installs after it. Do not combine windows with an hour outside of them.
- **Deadlines:** Windows installs and restarts at a deadline without regard to its schedule. The server therefore passes a deadline on only if it falls into the window that is open. A deadline that has passed counts from the next window on: the computer then installs as soon as it has searched, without waiting for the hour.
- **Deadlines from other policies** (*Specify deadlines for automatic updates and restarts*, Windows Update for Business, Intune) override day, hour and restart. The script warns if it finds one and changes nothing about it.
- **Virus definitions** follow the window as well. Computers that need them every day belong in a group without windows.
- **With *Notify*,** somebody at the computer starts the installation, also after the end of the window if the offer is still known.

## Faults

Every refusal is a SOAP fault with an error code Windows understands. Without one, Windows stops with 0x80244008.

| Fault | When |
|---|---|
| `ConfigChanged` | the settings have changed since the computer fetched them |
| `CookieExpired` | the cookie is older than a day, or the computer has been deleted in Vorrat |
| `RegistrationRequired` | the computer has not described itself yet |
| `ServerChanged`, `InvalidCookie` | the cookie comes from another server. The computer assigns its known updates to the numbers of this one |
| `ServerBusy` | too many new computers within an hour, in total or from one address, too many requests from one computer (600 a minute, 4 at a time), no room for a large answer within 20 seconds, or the database is not available |
| `InvalidParameters` | the request does not follow the specification |

Numbers of updates the server does not know are never an error; the computer is told to forget them. What is not a SOAP request at all gets only a status (400, 408, 413, 415).

## Limits

| Limit | Value | Beyond |
|---|---|---|
| requests per address and minute | `clientRequestsPerMinute`, 1200 | 429 |
| open requests, without files | 32 per address, 200 in total | 503 |
| size of a request | 4 MB; settings, cookies and registration 64 KB | 413 |
| large answers (1 MB and more) at the same time | one per computer, half of the room per address | wait, after 20 seconds `ServerBusy` |
| reading an answer | 256 KB within 30 seconds, 10 minutes in total | the connection ends |
| new computers per hour | setting, 500; a fifth of it per address | `ServerBusy`, event `computers.tooManyNew` or `computers.tooManyNewFrom` |
| change of the group by policy | once an hour per computer | the old group stays |

An address is a single one with IPv4 and a /64 network with IPv6. A computer that never registers disappears after a day.

## Watching

Events, for alert rules as well: `serving.updateFailed` (an update could not be downloaded or installed; once a day per update and error number) and `serving.scanFailed` (a computer could not search). One computer can cause at most 20 of each a day. A notice appears while new computers are refused.

Metrics of each node: `vorrat_client_calls_total{operation}`, `vorrat_client_faults_total{code}`, `vorrat_client_scans_total`, `vorrat_client_answer_bytes_total`, `vorrat_client_events_total`, `vorrat_client_computers_refused_total`.

## Tried with a real computer

A Windows 11 26H2 (build 26300), December 2026, against this server:

- search in stages, approval, and the offer with the next search
- the change from another server: its cookie is refused with `InvalidCookie`, and the computer assigns the updates it knows to the numbers of this server
- HTTPS with a certificate of the server's own authority; the authority had no name constraints at that time
- download in ranges and installation of a cumulative update of 14 GB
- reports of the search (event 147), of the state of all updates (156) and of the installation (183)

## Not yet confirmed with a real computer

- **Updates nobody has decided on.** `ReportPredeploymentCheck` and `AllowDeadline` are sent as `1`; the specification does not explain them. The computer did name updates it only checks, but in the trial all of those were installed ones. Check: an update without a decision that a computer needs has to be shown as needed.
- **A new deadline and a withdrawal.** Check that both reach a computer that already knows the update.
- **Keeping to the window.** Search interval, restart at the scheduled time and not making up for missed installations follow the descriptions Microsoft gives for these policies; they have not been tried on a real computer. Some of them are among the *Legacy Policies* of Windows 11. Check with one computer: it searches and installs inside the window, restarts 15 minutes later, and does nothing after having been off during the window.
- **A new version of Windows.** Check that a computer names its new version with the first search after a feature update, and that its next complete report follows.
- **Limits of the certificate authority.** Its name constraints are encoded the way public authorities do it (excluded address ranges where no address is allowed, an empty name where no name is). OpenSSL accepts the own names and refuses all others; the same test (`NameConstraintTests`) uses the check of Windows when it runs there. Before the first rollout, check on a real computer that a search works with a name and, if you use one, with an address.
- **Very large rules.** The rules of single older updates have more than 45 million characters. Such an answer goes out alone; whether Windows accepts it is not known.
