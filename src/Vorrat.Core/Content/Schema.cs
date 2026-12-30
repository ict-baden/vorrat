// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;

namespace Vorrat.Core.Content;

/// <summary>
/// Tabelle der Update-Dateien. Eine Zeile entsteht, sobald eine Datei gebraucht wird. <c>state</c>: <see cref="ContentState"/>; <c>requested_at</c>: zuletzt
/// angefordert; <c>unused_since</c>: seit wann sie keine Freigabe mehr braucht; <c>error</c>: <see cref="ErrorInfo"/> als JSON; <c>next_attempt_at</c>: frühester nächster
/// Versuch. Die Adresse bei Microsoft steht in <c>catalog_file_urls</c>. SHA-1 ist eindeutig: Bei zwei Dateien mit gleichem SHA-1 wäre eine gefälscht,
/// die zweite wird abgewiesen.
/// </summary>
public sealed class M001Content() : Migration("content", 1, "files", """
    CREATE TABLE content_files (
        sha256          TEXT    NOT NULL PRIMARY KEY,
        sha1            TEXT    NOT NULL,
        name            TEXT    NOT NULL,
        size            BIGINT  NOT NULL,
        state           TEXT    NOT NULL,
        requested_at    BIGINT  NOT NULL,
        ready_at        BIGINT,
        checked_at      BIGINT,
        unused_since    BIGINT,
        attempts        INTEGER NOT NULL DEFAULT 0,
        next_attempt_at BIGINT,
        error           TEXT
    );
    CREATE UNIQUE INDEX ux_content_files_sha1 ON content_files (sha1);
    CREATE INDEX ix_content_files_state ON content_files (state, requested_at);
    """);
