# Transfer packages: file format

A package carries updates from one Vorrat server to another that has no connection to the outside. It is an ordinary, **uncompressed tar archive** with a signed list of its contents. This page describes format version 1, and how to check a package by hand without Vorrat.

## Files on the data carrier

| Form | Names |
|---|---|
| one file | `vorrat-<sender>-<number>.vorrat` |
| several parts | `vorrat-<sender>-<number>.001.vorrat`, `.002.vorrat`, … up to 999 |
| unpacked | a folder with the contents of the archive |

The parts are the archive cut into pieces of the same size; only the last one is shorter. Joined in order they are the archive again. On FAT32, where a file can have at most 4 GiB − 1 byte, the server cuts by itself. exFAT and NTFS need no parts. While the server writes a part it is called `….vorrat.tmp`; such a file is not complete.

## Contents

In this order:

| Entry | Contents |
|---|---|
| `paket.json` | The list: sender, number, and name, size and SHA-256 of every further file |
| `paket.sig` | Signature over the bytes of `paket.json`: ECDSA on P-256 with SHA-256, DER |
| `absender.pem` | Public key of the sender (SubjectPublicKeyInfo, PEM) |
| `<name>.json` | Contents of other parts of Vorrat, `approvals.json` for approvals and groups. Optional. It is the complete state: approvals of all updates in `updates`, and all declined updates. What an earlier package contained and this one does not has been withdrawn. |
| `metadaten/<update id>.<revision>.xml` | Description of an update exactly as Microsoft delivered it |
| `dateien/<SHA-256>` | An update file |

There are no other names, no folders as entries of their own, no links and no compression. Every header is a plain `ustar` header: regular file, mode 0644, owner 0, time = `createdAt` of the list in whole seconds. Sizes from 8 GiB are binary, as GNU tar and bsdtar write them. Two empty blocks end the archive.

### `paket.json`

UTF-8. Every entry of `files` stands on a line of its own.

```json
{"format":"vorrat-paket","version":1,"createdAt":"2026-12-30T09:15:00.000Z","sender":{"name":"Office","fingerprint":"04711 65123 00815 31337 12345 54321 00042 60000"},"id":"0193f…","counter":12,"receiver":{"name":"Plant","fingerprint":"…"},"partBytes":4294967295,"updates":["b0000000-0000-4000-8000-000000000001"],"assumed":{"revisions":[],"files":[]},"files":[
{"name":"metadaten/b0000000-0000-4000-8000-000000000001.200.xml","size":2310,"sha256":"…"},
{"name":"dateien/9f86d081…","size":200000,"sha256":"9f86d081…"}
]}
```

| Field | Meaning |
|---|---|
| `format`, `version` | A server refuses other values. |
| `counter` | Number of the package at the sender. It only rises; gaps are normal. The receiver refuses a number it has already passed. |
| `receiver` | For whom the package was made, or `null`. Only a hint. |
| `partBytes` | Size of a part, or `null` for a single file. |
| `updates` | The updates the package is about, without their parts and prerequisites. |
| `assumed` | Revisions (`id.revision`) and files (SHA-256) the sender left out because the receiver has them. If one is missing there, the import does not begin. |

### Fingerprint

The first 16 bytes of the SHA-256 of the public key (DER), read as eight 16-bit numbers, most significant byte first, each written with five digits. Digits can be read out on the phone in every language.

## Checking a package by hand

You need `tar`, `openssl`, `sha256sum` and the usual tools of a Linux system. Put the file or all parts of **one** package into a folder of their own and go there. The tests of Vorrat run exactly these commands.

<!-- commands:begin -->
```bash
# Join the parts and unpack them into an empty folder
mkdir check
cat vorrat-*.vorrat | tar -xf - -C check
cd check

# 1. The signature: prints "Verified OK"
openssl dgst -sha256 -verify absender.pem -signature paket.sig paket.json

# 2. The fingerprint: compare it with the one the sending server shows
openssl pkey -pubin -in absender.pem -outform DER | openssl dgst -sha256 -binary | head -c 16 | od -An -v -tu2 -w16 --endian=big | xargs printf '%05d '; echo

# 3. Every file against the signed list: prints nothing but "all files match"
sed -nE 's/^\{"name":"([^"]+)","size":[0-9]+,"sha256":"([0-9a-f]{64})"\},?$/\2  \1/p' paket.json > ../list.txt
sha256sum --check --strict --quiet ../list.txt && echo "all files match"

# 4. Nothing besides the list: prints "nothing else"
find . -type f ! -name paket.json ! -name paket.sig ! -name absender.pem | sed 's|^\./||' | sort > ../found.txt
cut -c 67- ../list.txt | sort | diff - ../found.txt && echo "nothing else"

# 5. Every update file against the checksum in Microsoft's description: prints the files without one
for file in dateien/*; do
  digest=$(openssl dgst -sha256 -binary "$file" | base64)
  cat metadaten/*.xml | tr -d '\000' | grep -qF "$digest" || echo "not described in this package: $file"
done
```
<!-- commands:end -->

Step 1 only says that the list belongs to the key in the package. Whose key it is follows from step 2, and only if you got the fingerprint of the sender some other way: on the phone or from the accompanying note.

In a package with only the missing contents, step 5 may name files. Their description is in an earlier package; the receiving server looks it up in its catalogue.

## What the receiving server checks

In this order. Until everything is verified, nothing is taken over.

1. Header blocks and size of the three first entries, the signature, the form of the list: names only as in the table above, none twice, at most 100,000 files, sizes within their limits (list 32 MiB, description 256 MiB, contents of other parts 16 MiB).
2. The sender is confirmed, the number is higher than the last one, all parts are there and have the right size, everything in `assumed` exists here (except files a server without a network has deleted itself, because their updates are declined or replaced there), there is enough space.
3. Every byte once: the header of every file must look exactly as the list says, SHA-256 of every file, the id inside every description. For update files also size and SHA-1 from Microsoft's description; a file no description names is refused.

Where a file lies in the archive follows from the signed list alone. The server does not follow names, sizes or links from the archive, and never unpacks it to disk.

Then the update files are copied, and checked a second time while copying. The descriptions go into the catalogue, and in one last transaction they take effect together with the number of the package. If the import stops before that, computers and approvals notice nothing. Descriptions already stored are skipped by the next attempt; if the server itself crashes within this last step, they can already show up in the list of updates.

Approvals from a package take effect only if an administrator has allowed that for this sender. Otherwise they are suggestions. [Which decisions apply](api-transfer.md#approvals-from-packages).

## Key file and inventory

Both are small archives of the same kind with three entries only:

| File | Entries |
|---|---|
| `vorrat-absender-<name>.vorrat` | `absender.json`, `absender.sig`, `absender.pem` |
| `vorrat-bestand-<name>.vorrat` | `bestand.json`, `bestand.sig`, `absender.pem` |

`absender.json` has `format` (`vorrat-absender`), `version`, `createdAt` and `sender`. `bestand.json` (`vorrat-bestand`) adds `revisions` and `files`, everything this server has. `format` is part of what is signed, so one kind can never be passed off as another.
