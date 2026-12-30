// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;

namespace Vorrat.Core.Computers;

/// <summary>
/// Tabellen der Rechner.
/// <list type="bullet">
/// <item><c>computer_groups</c> – <c>wave</c>: <see cref="Wave"/> oder leer. Von Anfang an da sind „Nicht zugeordnet“ (<c>built_in = 1</c>) und je Welle eine Gruppe.
/// <c>text_key</c>: Textschlüssel statt des Namens; leer, sobald jemand sie umbenennt.</item>
/// <item><c>computers</c> – <c>assigned_by</c>: <c>server</c> oder <c>policy</c>, <see cref="GroupAssignment"/>. <c>grouped_at</c>: seit wann er in seiner Gruppe ist. <c>first_from</c>: woher er zuerst kam,
/// als Schlüssel zum Zählen (<see cref="Vorrat.Core.Security.Networks.CountingKey"/>). <c>windows_version</c> ist der genaue Stand
/// (<c>10.0.26300.1234</c>, <see cref="WindowsVersions"/>), <c>os_*</c> die Angaben aus <c>RegisterComputer</c>; <c>os_version</c> und <c>os_build</c> berichtigt jede Suche, denn nach ihnen richtet sich,
/// welche Updates auf den Rechner passen können. <c>other_name</c>, <c>other_name_at</c>: der vorige Name dieser Kennung;
/// <c>duplicate_at</c>: wann er zuletzt zurückkam, dann benutzen mehrere Rechner dieselbe Kennung. <c>offer_id</c>: was der Rechner bei seiner letzten vollständigen Meldung geprüft hat.</item>
/// <item><c>computer_offers</c> – je verschiedener Auswahl geprüfter Updates eine Zeile, für viele Rechner gemeinsam; <c>updates</c>: Kennungen zu je 16 Byte. Was darin steht
/// und in <c>computer_updates</c> fehlt, passt nicht zum Rechner. So kostet „passt nicht“, der weitaus häufigste Zustand, keine Zeile.</item>
/// <item><c>computer_updates</c> – letzter Zustand je Update; <c>state</c>: <see cref="Vorrat.Protocol.UpdateState"/>, <c>error</c>: Fehlernummer (HRESULT) als Zahl.
/// <c>notApplicable</c> steht hier nie, auch nicht statt eines gemeldeten <c>installed</c>, das nicht stimmen kann; <c>unknown</c> nur nach dem Entfernen eines Updates bis zur nächsten vollständigen Meldung. <c>at</c>: seit wann.</item>
/// <item><c>computer_events</c> – Verlauf für die Einzelansicht; <c>id</c> ist die Kennung, die der Rechner dem Ereignis gab; sie schützt vor doppeltem Zählen und gilt nur für ihn.</item>
/// </list>
/// </summary>
public sealed class M001Computers() : Migration("computers", 1, "computers", """
    CREATE TABLE computer_groups (
        id          TEXT    NOT NULL PRIMARY KEY,
        name        TEXT    NOT NULL,
        name_key    TEXT    NOT NULL,
        text_key    TEXT,
        description TEXT,
        wave        TEXT,
        position    INTEGER NOT NULL,
        built_in    INTEGER NOT NULL,
        created_at  BIGINT  NOT NULL,
        created_by  TEXT,
        updated_at  BIGINT  NOT NULL,
        updated_by  TEXT,
        version     INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_computer_groups_name_key ON computer_groups (name_key);
    INSERT INTO computer_groups (id, name, name_key, text_key, wave, position, built_in, created_at, updated_at, version) VALUES
        ('00000000000000000000000000000001', 'Unassigned', 'unassigned', 'computers.group.unassigned', NULL, 1000000, 1, 0, 0, 1),
        ('00000000000000000000000000000002', 'Test', 'test', 'computers.group.test', 'test', 1, 0, 0, 0, 1),
        ('00000000000000000000000000000003', 'Pilot', 'pilot', 'computers.group.pilot', 'pilot', 2, 0, 0, 0, 1),
        ('00000000000000000000000000000004', 'Production', 'production', 'computers.group.production', 'production', 3, 0, 0, 0, 1);

    CREATE TABLE computers (
        id               TEXT    NOT NULL PRIMARY KEY,
        client_id        TEXT    NOT NULL,
        name             TEXT    NOT NULL,
        name_key         TEXT    NOT NULL,
        group_id         TEXT    NOT NULL REFERENCES computer_groups (id),
        assigned_by      TEXT    NOT NULL,
        grouped_at       BIGINT  NOT NULL,
        requested_group  TEXT,
        note             TEXT,
        address          TEXT,
        registered_at    BIGINT,
        os_name          TEXT,
        os_version       TEXT,
        os_build         INTEGER,
        os_product_type  INTEGER,
        windows_version  TEXT,
        language         TEXT,
        architecture     TEXT,
        manufacturer     TEXT,
        model            TEXT,
        bios_version     TEXT,
        client_version   TEXT,
        other_name       TEXT,
        other_name_at    BIGINT,
        duplicate_at     BIGINT,
        offer_id         TEXT,
        first_seen_at    BIGINT  NOT NULL,
        first_from       TEXT    NOT NULL,
        last_seen_at     BIGINT  NOT NULL,
        last_sync_at     BIGINT,
        last_report_at   BIGINT,
        last_error       INTEGER,
        last_error_at    BIGINT,
        restarted_at     BIGINT,
        updated_at       BIGINT  NOT NULL,
        version          INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_computers_client ON computers (client_id);
    CREATE INDEX ix_computers_group ON computers (group_id);
    CREATE INDEX ix_computers_name ON computers (name_key);
    CREATE INDEX ix_computers_first_seen ON computers (first_seen_at);

    CREATE TABLE computer_offers (
        id      TEXT   NOT NULL PRIMARY KEY,
        updates {BLOB} NOT NULL,
        used_at BIGINT NOT NULL
    );

    CREATE TABLE computer_updates (
        computer_id TEXT    NOT NULL REFERENCES computers (id) ON DELETE CASCADE,
        update_id   TEXT    NOT NULL,
        revision    INTEGER,
        state       TEXT    NOT NULL,
        error       INTEGER,
        at          BIGINT  NOT NULL,
        PRIMARY KEY (computer_id, update_id)
    );
    CREATE INDEX ix_computer_updates_update ON computer_updates (update_id, state, computer_id);

    CREATE TABLE computer_events (
        computer_id TEXT    NOT NULL REFERENCES computers (id) ON DELETE CASCADE,
        id          TEXT    NOT NULL,
        at          BIGINT  NOT NULL,
        received_at BIGINT  NOT NULL,
        event_id    INTEGER NOT NULL,
        update_id   TEXT,
        revision    INTEGER,
        error       INTEGER,
        PRIMARY KEY (computer_id, id)
    );
    CREATE INDEX ix_computer_events_computer ON computer_events (computer_id, at);
    CREATE INDEX ix_computer_events_received ON computer_events (received_at);
    """);
