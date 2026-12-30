// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;

namespace Vorrat.Core.Reports;

/// <summary>
/// Tabellen der Berichte.
/// <list type="bullet">
/// <item><c>report_standings</c> – Tagesstände für Verlauf und Nachweis: je Tag (<c>2026-12-30</c>, Zeitzone des Servers) und Gruppe eine Zeile. Der Name der Gruppe steht dabei, damit
/// der Verlauf auch nach dem Löschen der Gruppe stimmt; deshalb kein Fremdschlüssel.</item>
/// <item><c>report_reasons</c> – von Hand eingetragene Gründe, warum etwas offen ist; <c>update_id</c> leer: gilt für den ganzen Rechner.</item>
/// </list>
/// </summary>
public sealed class M001Reports() : Migration("reports", 1, "standings", """
    CREATE TABLE report_standings (
        day        TEXT    NOT NULL,
        group_id   TEXT    NOT NULL,
        group_name TEXT    NOT NULL,
        up_to_date INTEGER NOT NULL,
        behind     INTEGER NOT NULL,
        failed     INTEGER NOT NULL,
        silent     INTEGER NOT NULL,
        approved   INTEGER NOT NULL,
        undecided  INTEGER NOT NULL,
        PRIMARY KEY (day, group_id)
    );

    CREATE TABLE report_reasons (
        computer_id TEXT   NOT NULL REFERENCES computers (id) ON DELETE CASCADE,
        update_id   TEXT   NOT NULL,
        reason      TEXT   NOT NULL,
        updated_at  BIGINT NOT NULL,
        updated_by  TEXT   NOT NULL,
        PRIMARY KEY (computer_id, update_id)
    );
    """);
