// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;

namespace Vorrat.Core.Sync;

/// <summary>
/// Tabellen des Abgleichs.
/// <list type="bullet">
/// <item><c>sync_selection</c> – ausgewählte Produkte und Klassifikationen (<c>kind</c>: <c>product</c>, <c>classification</c>). <c>synced_at</c> ist leer, solange
/// noch kein vollständiger Lauf sie enthielt; solche gehen als <c>UpstreamFilter.AddedSinceAnchor</c> an Microsoft.</item>
/// <item><c>sync_anchors</c> – <c>name</c>: <c>categories</c> oder <c>updates</c>. Gespeichert wird ein Anker in derselben Transaktion wie die Veröffentlichung des Katalogs.</item>
/// <item><c>sync_runs</c> – Läufe mit Fortschritt; <c>error</c> ist <see cref="ErrorInfo"/> als JSON, <c>detail</c> technische Einzelheiten.</item>
/// </list>
/// </summary>
public sealed class M001Sync() : Migration("sync", 1, "sync", """
    CREATE TABLE sync_selection (
        category_id TEXT   NOT NULL PRIMARY KEY,
        kind        TEXT   NOT NULL,
        added_at    BIGINT NOT NULL,
        added_by    TEXT,
        synced_at   BIGINT
    );

    CREATE TABLE sync_anchors (
        name       TEXT   NOT NULL PRIMARY KEY,
        anchor     TEXT   NOT NULL,
        updated_at BIGINT NOT NULL
    );

    CREATE TABLE sync_runs (
        id             TEXT    NOT NULL PRIMARY KEY,
        trigger_kind   TEXT    NOT NULL,
        scope          TEXT    NOT NULL,
        state          TEXT    NOT NULL,
        requested_by   TEXT,
        started_at     BIGINT  NOT NULL,
        finished_at    BIGINT,
        done           INTEGER NOT NULL DEFAULT 0,
        total          INTEGER NOT NULL DEFAULT 0,
        received_bytes BIGINT  NOT NULL DEFAULT 0,
        new_updates    INTEGER NOT NULL DEFAULT 0,
        rejected       INTEGER NOT NULL DEFAULT 0,
        error          TEXT,
        detail         TEXT
    );
    CREATE INDEX ix_sync_runs_started ON sync_runs (started_at);
    """);
