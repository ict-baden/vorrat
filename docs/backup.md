# Backup and restore

A backup consists of two parts: the **database** and the **master key** (file `schluessel` in the data folder, or `VORRAT_MASTER_KEY`). Stored secrets, for example the password of the mail server and the private key of the certificate authority for the Windows access, can only be read with the matching key. Whoever has both can read them, so keep the two in different places. With the key of the certificate authority somebody could imitate your update server towards the computers, but only under the names the authority is [limited to](installation.md#two-addresses).

## SQLite

```bash
vorrat backup                                  # into the folder "backup" of the data folder
vorrat backup --output /mnt/backup/monday.zip
vorrat backup --include-key --output …         # with the master key; keep this file safe
```

The command works while the server runs. It takes a consistent copy, checks it and packs it together with a checksum. The certificate authority for the Windows access is part of the file. An existing file is never overwritten. If the server uses another data folder, add `--data <folder>`. Copying `vorrat.db` by hand while the server runs does not give a usable backup.

Before an update changes the structure of the database, the server makes a backup by itself (`vor-aktualisierung-….zip`) and keeps the last three.

### Every day

*Administration › Backups* shows the backups on the server, makes one at once and leads to the schedule (*Settings › Backups*): every day at a chosen hour, keeping the last 14 or as many as you set. The first one is made a few minutes after switching it on. Only backups made by the schedule are removed; those made by hand and the database set aside while restoring stay until somebody deletes the file. If a backup fails, the page and a notice say so, and the server tries again. Permission: `operations.backup`.

These files lie on the same computer as the database. Copy the folder `backup` of the data folder to another one regularly, and the master key separately; the scheduled backups never contain it. They cannot be downloaded or deleted in the browser on purpose: a backup contains all data, and an account in the wrong hands should reach neither the copies nor the originals.

### Restore

1. Stop the server.
2. `vorrat restore monday.zip`
3. Start the server.

The command checks the file completely before it touches anything. The present database is kept in `backup` as `vor-wiederherstellung-….db`; if a step fails, it stays in use. At the next start the server cleans up what belonged to the old state: all sessions end, so everybody signs in again. If the backup contains the key, the key is restored too; otherwise a note says whether the present key fits. The certificate authority for the Windows access comes back as well, because the computers trust that one: if the new server has already created an authority of its own, it is moved to `backup`. Without the matching key the authority cannot be opened and the server does not start. A backup of a newer version is refused: update Vorrat first.

**The old state comes back completely.** Users, roles, API keys and passwords that were removed or changed after the backup are valid again. Go through them after every restore, and withdraw again what had been withdrawn.

**The files of the updates are not part of a backup.** If the folder for them (`inhalt`, or `contentFolder`) with its marker `vorrat-inhalt.txt` is missing after the restore, the command says so. The server then neither downloads nor imports files and offers no updates to computers, because the disk might only not be connected. Before you start it:

- If the files still exist, connect the disk or put the folder back.
- If they are lost, create the folder with an empty file `vorrat-inhalt.txt` in it. Both have to be writable for the account of the service. The server checks at the start what is missing and downloads it again. A server without a network cannot do that: take a new inventory of it to the sender (*Transfer › Other servers*) and have a package created with it.

## PostgreSQL

Use the tools of PostgreSQL. `backup` and `restore` refuse to work here.

```bash
pg_dump --format=custom --file=vorrat.dump vorrat
```

To restore:

1. Stop all servers.
2. Load the file into an empty database: `pg_restore --dbname=vorrat vorrat.dump`
3. Make sure that the matching master key is in place.
4. **Do not leave this out:** run `vorrat restore --after-pg-restore` on one server, with the same settings (`--data`, `VORRAT_…`) as usual.
5. Start the servers again.

Step 4 does what `restore` does with SQLite: it ends the sessions of the old state. Without it, sessions that have been ended since then would be valid again. The command refuses to work while a server uses the database; after a dump that is only a few seconds old, wait a minute. The note above about users and API keys applies here as well.

The server does **not** back up PostgreSQL before an update. Run `pg_dump` first. The certificate authority for the Windows access lies in the data folder, not in the database: save the folder `windows-zugang` as well.

## Check a backup

Restore it from time to time into an empty folder and start it on another port:

```bash
vorrat restore monday.zip --data ./check
vorrat audit verify --data ./check
vorrat --data ./check --urls http://127.0.0.1:9399 --client-urls none
```

This test server acts like the real one: it sends mails and calls webhooks. Separate it from the network before you start it.
