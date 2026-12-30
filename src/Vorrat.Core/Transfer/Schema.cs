// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;

namespace Vorrat.Core.Transfer;

/// <summary>
/// Tabellen der Übergabe.
/// <list type="bullet">
/// <item><c>transfer_identity</c> – Schlüsselpaar dieses Servers (ECDSA P-256), genau eine Zeile. <c>secret</c>: privater Schlüssel, verschlüsselt mit
/// <see cref="Security.ISecretProtector"/>, Zweck <c>transfer.identity</c>. <c>counter</c>: Zähler des letzten ausgegebenen Pakets.</item>
/// <item><c>transfer_peers</c> – andere Server. Als Absender: <c>trusted_at</c> nach Bestätigung des Fingerabdrucks, <c>last_counter</c> des letzten eingelesenen Pakets. Als
/// Empfänger: <c>inventory_sha256</c>, dessen Bestandsliste im Inhaltsspeicher, <c>inventory_at</c> nach dessen Uhr, <c>inventory_received_at</c> nach unserer.
/// <c>accept_approvals</c>: Freigaben aus seinen Paketen gelten ohne Rückfrage. <c>public_key</c>: SubjectPublicKeyInfo als Base64.</item>
/// <item><c>transfer_packages</c> – ausgegebene und eingelesene Pakete; <c>summary</c> (JSON): Inhalt und Hinweise; <c>location</c>: Ordner auf dem Server, leer beim
/// Herunterladen. Beim Ausgeben sind <c>done_bytes</c> sicher auf dem Datenträger; dort geht es nach einer Unterbrechung weiter.</item>
/// <item><c>transfer_contents</c> – aufbewahrte Teile eines Pakets: <c>paket.json</c>, <c>paket.sig</c> und die Inhalte weiterer Module. <c>state</c> nur bei diesen nach
/// dem Einlesen: <c>applied</c>, <c>suggested</c> oder <c>outdated</c> (ein neueres Paket brachte einen neuen Vorschlag).</item>
/// </list>
/// </summary>
public sealed class M001Transfer() : Migration("transfer", 1, "transfer", """
    CREATE TABLE transfer_identity (
        id          TEXT   NOT NULL PRIMARY KEY,
        public_key  TEXT   NOT NULL,
        fingerprint TEXT   NOT NULL,
        secret      TEXT   NOT NULL,
        counter     BIGINT NOT NULL,
        created_at  BIGINT NOT NULL
    );

    CREATE TABLE transfer_peers (
        id               TEXT    NOT NULL PRIMARY KEY,
        name             TEXT    NOT NULL,
        public_key       TEXT    NOT NULL,
        fingerprint      TEXT    NOT NULL,
        trusted_at       BIGINT,
        trusted_by       TEXT,
        last_counter     BIGINT  NOT NULL,
        inventory_sha256 TEXT,
        inventory_at     BIGINT,
        inventory_received_at BIGINT,
        accept_approvals INTEGER NOT NULL DEFAULT 0,
        created_at       BIGINT  NOT NULL,
        updated_at       BIGINT  NOT NULL,
        version          INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_transfer_peers_fingerprint ON transfer_peers (fingerprint);

    CREATE TABLE transfer_packages (
        id           TEXT    NOT NULL PRIMARY KEY,
        direction    TEXT    NOT NULL,
        state        TEXT    NOT NULL,
        phase        TEXT,
        peer_id      TEXT    REFERENCES transfer_peers (id) ON DELETE SET NULL,
        peer_name    TEXT,
        counter      BIGINT,
        location     TEXT,
        requested_by TEXT,
        started_at   BIGINT  NOT NULL,
        finished_at  BIGINT,
        done_bytes   BIGINT  NOT NULL DEFAULT 0,
        total_bytes  BIGINT  NOT NULL DEFAULT 0,
        summary      TEXT,
        error        TEXT
    );
    CREATE INDEX ix_transfer_packages_started ON transfer_packages (started_at);
    CREATE INDEX ix_transfer_packages_peer ON transfer_packages (peer_id, direction, state);

    CREATE TABLE transfer_contents (
        package_id     TEXT NOT NULL REFERENCES transfer_packages (id) ON DELETE CASCADE,
        name           TEXT NOT NULL,
        content_sha256 TEXT NOT NULL,
        state          TEXT,
        PRIMARY KEY (package_id, name)
    );
    """);
