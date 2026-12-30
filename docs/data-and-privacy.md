# Data and privacy

What a Vorrat server stores, where it connects, and how to delete it. In short: everything stays on your server. There is no telemetry, no update check and no account with us; ICT Baden receives no data. Whoever runs the server is responsible for the personal data in it.

## What is stored

Everything is in the database and in the [data folder](installation.md#data-folder) of the server.

| Data | Where to see and limit it |
|---|---|
| **Accounts:** name, user name, email address, language, groups, roles; passwords only as a hash | *Users* |
| **Sessions and accesses:** time, address, kind of browser or computer | *Users*, own account |
| **Windows computers:** name, network address, version, language and architecture of Windows, manufacturer, model and BIOS version, which updates are needed, installed or failed, and when; notes and reasons people enter. The history of single events is kept for 90 days by default. The signed-in user of a computer is not transmitted. | *Computers*, *Settings › Computers* |
| **Decisions about updates:** who approved, declined or withdrew what and when, with comment. Kept for good as evidence, also after a group is deleted. | *Reports*, *Audit log* |
| **Daily figures:** number of computers by standing for every group, for 400 days | *Overview* |
| **Transfer packages:** other servers with their public key, who created or imported a package. A package contains updates and, if chosen, approvals with their comments and names of groups; never computers or accounts. | *Transfer* |
| **Events and alerts:** what happened on the server and which alerts were sent | *Administration*. How long they are kept is set under *Settings › Retention*. |
| **Audit log:** who changed what and when, with the network address | *Audit log*. It cannot be changed, only exported. |
| **Mails and webhooks** that wait or were sent | *Administration* |
| **Log files** of the server | data folder, 30 days by default |

Passwords and keys for other systems are encrypted with the master key of the server (file `schluessel`), and so are the private keys of the certificate authority for the Windows access. [Backups](backup.md) contain the same data and have to be protected in the same way.

## Connections

The server gets updates from Microsoft once somebody starts the first sync, unless it is set to packages only. Microsoft sees the address of your network, a random identifier of the installation, the selected products and classifications, and which files are downloaded. Names, computers and their state are never sent.

Beyond that the server connects only to systems somebody has set up on it: mail server, sign-in services and webhooks. Windows computers connect to the server; it never contacts them by itself. The browser loads everything from the server itself, no fonts or scripts from elsewhere. Links to the documentation and to ict-baden.de open only when somebody clicks them.

The demo (`--demo`) uses made-up data in a temporary folder and deletes it at the end. For its language it looks at the language of your system. It connects only to the computer it runs on.

## Deleting

- **A person:** delete the account. The name and the network addresses it was used from stay in the audit log, which cannot be changed; the name also stays in decisions about updates.
- **A computer:** delete it under *Computers*; its state, history and reasons go with it. With *Settings › Computers* the server does this by itself after a number of days without contact. What only announced itself and never registered disappears after a day in any case. A computer that reports again is created anew.
- **Everything:** stop the server, `vorrat service uninstall`, then delete the data folder, the PostgreSQL database if you use one, and the backups.

If you ask for help, please do not send databases, keys or lists of your computers; see [SUPPORT.md](../SUPPORT.md).
