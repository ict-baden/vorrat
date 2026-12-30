// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;

namespace Vorrat.Core.Catalog;

/// <summary>
/// Tabellen des Katalogs. Kennungen von Updates stehen als Text in der Form <c>0fa1201d-4330-4fa8-8ae9-b877473b6441</c> (<see cref="UpdateIds"/>).
/// <list type="bullet">
/// <item><c>catalog_sequence</c>, <c>catalog_revisions</c> – vergebene Nummern. Hier wird nie gelöscht: Windows merkt sich die Nummern.</item>
/// <item><c>catalog_updates</c> – je vorhandener Revision eine Zeile. <c>size</c>, <c>reboot</c> und <c>superseded</c> entstehen beim Veröffentlichen aus
/// dem ganzen Bestand, <c>own_size</c> und <c>own_reboot</c> stammen aus der Revision selbst. <c>own_builds</c>: Fassungen von Windows 10.0, auf die sie nach ihrer eigenen
/// Regel passen kann, in der Schreibweise von <see cref="Vorrat.Upstream.Metadata.WindowsBuilds"/>; leer heißt keine, <c>NULL</c> heißt, die Regel sagt nichts dazu.</item>
/// <item><c>catalog_contents</c> – Verweise in den Inhaltsspeicher: <c>metadata</c> (ursprüngliches XML), <c>core</c>, <c>extended</c>.</item>
/// <item><c>catalog_texts</c> – nur die Sprachen der Oberfläche; alle übrigen stehen im Teil <c>extended</c>.</item>
/// </list>
/// </summary>
public sealed class M001Catalog() : Migration("catalog", 1, "updates", """
    CREATE TABLE catalog_sequence (
        id   INTEGER NOT NULL PRIMARY KEY,
        next BIGINT  NOT NULL
    );
    INSERT INTO catalog_sequence (id, next) VALUES (1, 1);

    CREATE TABLE catalog_revisions (
        revision_id INTEGER NOT NULL PRIMARY KEY,
        update_id   TEXT    NOT NULL,
        revision    INTEGER NOT NULL,
        assigned_at BIGINT  NOT NULL,
        removed_at  BIGINT
    );
    CREATE UNIQUE INDEX ux_catalog_revisions_identity ON catalog_revisions (update_id, revision);

    CREATE TABLE catalog_updates (
        revision_id         INTEGER NOT NULL PRIMARY KEY REFERENCES catalog_revisions (revision_id),
        update_id           TEXT    NOT NULL,
        revision            INTEGER NOT NULL,
        kind                TEXT    NOT NULL,
        is_latest           INTEGER NOT NULL,
        is_deployable       INTEGER NOT NULL,
        is_expired          INTEGER NOT NULL,
        is_beta             INTEGER NOT NULL,
        is_encrypted        INTEGER NOT NULL,
        has_eula            INTEGER NOT NULL,
        can_uninstall       INTEGER NOT NULL,
        category_type       TEXT,
        excluded_by_default INTEGER NOT NULL,
        title               TEXT    NOT NULL,
        kb                  TEXT,
        bulletin            TEXT,
        severity            TEXT,
        classification_id   TEXT,
        created_at          BIGINT,
        imported_at         BIGINT  NOT NULL,
        own_size            BIGINT  NOT NULL,
        own_reboot          TEXT    NOT NULL,
        own_builds          TEXT,
        size                BIGINT  NOT NULL,
        reboot              TEXT    NOT NULL,
        superseded          INTEGER NOT NULL,
        core_size           INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_catalog_updates_identity ON catalog_updates (update_id, revision);
    CREATE INDEX ix_catalog_updates_list ON catalog_updates (is_deployable, is_latest, created_at);

    CREATE TABLE catalog_contents (
        revision_id    INTEGER NOT NULL REFERENCES catalog_updates (revision_id) ON DELETE CASCADE,
        part           TEXT    NOT NULL,
        content_sha256 TEXT    NOT NULL,
        PRIMARY KEY (revision_id, part)
    );
    CREATE INDEX ix_catalog_contents_content ON catalog_contents (content_sha256);

    CREATE TABLE catalog_texts (
        revision_id     INTEGER NOT NULL REFERENCES catalog_updates (revision_id) ON DELETE CASCADE,
        language        TEXT    NOT NULL,
        title           TEXT    NOT NULL,
        description     TEXT,
        uninstall_notes TEXT,
        more_info_url   TEXT,
        support_url     TEXT,
        PRIMARY KEY (revision_id, language)
    );

    CREATE TABLE catalog_prerequisites (
        revision_id INTEGER NOT NULL REFERENCES catalog_updates (revision_id) ON DELETE CASCADE,
        group_no    INTEGER NOT NULL,
        update_id   TEXT    NOT NULL,
        is_category INTEGER NOT NULL,
        PRIMARY KEY (revision_id, group_no, update_id)
    );

    CREATE TABLE catalog_bundles (
        revision_id INTEGER NOT NULL REFERENCES catalog_updates (revision_id) ON DELETE CASCADE,
        group_no    INTEGER NOT NULL,
        update_id   TEXT    NOT NULL,
        revision    INTEGER NOT NULL,
        PRIMARY KEY (revision_id, group_no, update_id, revision)
    );
    CREATE INDEX ix_catalog_bundles_member ON catalog_bundles (update_id, revision);

    CREATE TABLE catalog_supersedes (
        revision_id INTEGER NOT NULL REFERENCES catalog_updates (revision_id) ON DELETE CASCADE,
        update_id   TEXT    NOT NULL,
        PRIMARY KEY (revision_id, update_id)
    );

    CREATE TABLE catalog_files (
        revision_id   INTEGER NOT NULL REFERENCES catalog_updates (revision_id) ON DELETE CASCADE,
        position      INTEGER NOT NULL,
        kind          TEXT    NOT NULL,
        name          TEXT    NOT NULL,
        size          BIGINT  NOT NULL,
        sha1          TEXT    NOT NULL,
        sha256        TEXT,
        patching_type TEXT,
        is_encrypted  INTEGER NOT NULL,
        PRIMARY KEY (revision_id, position)
    );
    CREATE INDEX ix_catalog_files_sha1 ON catalog_files (sha1);

    CREATE TABLE catalog_file_urls (
        sha1       TEXT   NOT NULL PRIMARY KEY,
        url        TEXT   NOT NULL,
        updated_at BIGINT NOT NULL
    );
    """);

/// <summary>Schreibweise der Kennungen von Updates in der Datenbank.</summary>
public static class UpdateIds
{
    /// <summary>Text für eine Spalte.</summary>
    public static string Text(Guid id) => id.ToString("D");

    /// <summary>Texte für <c>{IN …}</c>.</summary>
    public static string List(IEnumerable<Guid> ids) => JsonList.Of(ids.Select(Text));
}
