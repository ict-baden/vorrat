// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;

namespace Vorrat.Core.Approvals;

/// <summary>
/// Tabellen der Freigaben.
/// <list type="bullet">
/// <item><c>approvals</c> – je Update und Gruppe höchstens eine Zeile; <c>group_id</c> ist leer genau bei <c>action = 'declined'</c>. <c>rollout_id</c>, <c>rule_id</c>: aus einer
/// Verteilung oder von einer Regel. <c>sender</c>: aus einem Paket, Fingerabdruck des Absenders; ein späteres Paket von ihm darf genau diese Zeilen ändern, bis hier jemand selbst entscheidet. <c>reason</c>: Bemerkung. <c>eula_accepted_by</c>: wer den Lizenzbedingungen zugestimmt hat. Mit der Gruppe verschwinden ihre Freigaben.</item>
/// <item><c>approval_changes</c> – was sich an einer Zeile nicht mehr ablesen lässt, weil es sie nicht mehr gibt: wann für eine Gruppe (leer: alle) die Entscheidung zu einem Update
/// oder, bei leerem <c>update_id</c>, ein Wartungsfenster zuletzt wegfiel oder sich änderte. Daran merkt der Windows-Zugang, dass er Rechnern etwas mitteilen muss.</item>
/// <item><c>approval_history</c> – jede Entscheidung für den Nachweis, nur angefügt und ohne Fremdschlüssel: Sie bleibt, wenn Freigabe, Gruppe oder Regel verschwinden. <c>action</c>:
/// <see cref="ApprovalAction"/> oder <c>withdrawn</c> (zurückgenommen); <c>group_id</c> leer: für alle Gruppen.</item>
/// <item><c>maintenance_windows</c> – wiederkehrendes Fenster. <c>days</c>: Summe aus 1 (Montag) bis 64 (Sonntag), der Tag des Beginns;
/// <c>start_minute</c>: 0 bis 1439; <c>duration_minutes</c>: bis 10080, auch über Mitternacht. <c>week_of_month</c>: 1 bis 4 oder 5 für die letzte, leer für jede.
/// <c>time_zone</c>: Name nach IANA; Beginn und Ende sind Uhrzeiten dieser Zone.</item>
/// <item><c>maintenance_blackouts</c> – einmalige Sperrzeit; <c>group_id</c> leer: für alle Gruppen.</item>
/// <item><c>approval_rules</c> – automatische Regeln. <c>definition</c> (JSON): <see cref="ApprovalRuleDefinition"/>. <c>applies_from</c>: Nur was danach in den Katalog kam, entscheidet
/// sie von selbst. <c>approval_rule_updates</c>: worüber sie je Gruppe nicht mehr von selbst entscheidet (<c>blocked</c>), weil sie es schon getan hat (<c>decided</c>)
/// oder weil jemand eine Entscheidung zurückgenommen oder eine Verteilung abgebrochen hat; dann steht es bei jeder Regel. <c>group_id</c> leer: für alle Gruppen, auch später angelegte.</item>
/// <item><c>rollouts</c> – Verteilungen. <c>state</c>: <see cref="RolloutState"/>, <c>paused_reason</c>: <see cref="RolloutPause"/>, <c>wave</c>: die jetzige Welle, <c>max_failed</c>: bei mehr Rechnern mit
/// Fehler hält sie an, <c>min_percent</c>: so viele müssen installiert haben. <c>switched_at</c>: zuletzt angehalten oder fortgesetzt, <c>failures_from</c>: ältere Fehler hat jemand beim Fortsetzen hingenommen.</item>
/// <item><c>rollout_waves</c> – je Welle: <c>wait_hours</c> bis zur nächsten, <c>automatic = 0</c> wartet auf jemanden. <c>wait_from</c>: Beginn der Wartezeit, nach dem Fortsetzen neu.</item>
/// <item><c>rollout_events</c> – Verlauf; Text <c>approvals.rollout.event.&lt;type&gt;</c>.</item>
/// </list>
/// </summary>
public sealed class M001Approvals() : Migration("approvals", 1, "approvals", """
    CREATE TABLE approval_rules (
        id           TEXT    NOT NULL PRIMARY KEY,
        name         TEXT    NOT NULL,
        name_key     TEXT    NOT NULL,
        enabled      INTEGER NOT NULL,
        definition   TEXT    NOT NULL,
        applies_from BIGINT  NOT NULL,
        created_at   BIGINT  NOT NULL,
        created_by   TEXT,
        updated_at   BIGINT  NOT NULL,
        updated_by   TEXT,
        version      INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_approval_rules_name_key ON approval_rules (name_key);

    CREATE TABLE approval_rule_updates (
        rule_id   TEXT    NOT NULL REFERENCES approval_rules (id) ON DELETE CASCADE,
        update_id TEXT    NOT NULL,
        group_id  TEXT    NOT NULL,
        decided   INTEGER NOT NULL,
        blocked   INTEGER NOT NULL,
        at        BIGINT  NOT NULL,
        PRIMARY KEY (rule_id, update_id, group_id)
    );

    CREATE TABLE rollouts (
        id            TEXT    NOT NULL PRIMARY KEY,
        name          TEXT    NOT NULL,
        state         TEXT    NOT NULL,
        wave          TEXT    NOT NULL,
        rule_id       TEXT    REFERENCES approval_rules (id) ON DELETE SET NULL,
        min_percent   INTEGER NOT NULL,
        max_failed    INTEGER NOT NULL,
        deadline_days INTEGER,
        paused_reason TEXT,
        switched_at   BIGINT  NOT NULL,
        failures_from BIGINT  NOT NULL,
        created_at    BIGINT  NOT NULL,
        created_by    TEXT,
        updated_at    BIGINT  NOT NULL,
        finished_at   BIGINT,
        version       INTEGER NOT NULL
    );
    CREATE INDEX ix_rollouts_state ON rollouts (state, created_at);

    CREATE TABLE rollout_updates (
        rollout_id TEXT NOT NULL REFERENCES rollouts (id) ON DELETE CASCADE,
        update_id  TEXT NOT NULL,
        PRIMARY KEY (rollout_id, update_id)
    );
    CREATE INDEX ix_rollout_updates_update ON rollout_updates (update_id);

    CREATE TABLE rollout_waves (
        rollout_id  TEXT    NOT NULL REFERENCES rollouts (id) ON DELETE CASCADE,
        wave        TEXT    NOT NULL,
        position    INTEGER NOT NULL,
        automatic   INTEGER NOT NULL,
        wait_hours  INTEGER NOT NULL,
        started_at  BIGINT,
        wait_from   BIGINT,
        finished_at BIGINT,
        PRIMARY KEY (rollout_id, wave)
    );

    CREATE TABLE rollout_events (
        id         TEXT   NOT NULL PRIMARY KEY,
        rollout_id TEXT   NOT NULL REFERENCES rollouts (id) ON DELETE CASCADE,
        at         BIGINT NOT NULL,
        type       TEXT   NOT NULL,
        wave       TEXT,
        actor      TEXT,
        args       TEXT   NOT NULL
    );
    CREATE INDEX ix_rollout_events_rollout ON rollout_events (rollout_id, at);

    CREATE TABLE approvals (
        id               TEXT   NOT NULL PRIMARY KEY,
        update_id        TEXT   NOT NULL,
        group_id         TEXT   REFERENCES computer_groups (id) ON DELETE CASCADE,
        action           TEXT   NOT NULL,
        deadline         BIGINT,
        rollout_id       TEXT   REFERENCES rollouts (id) ON DELETE SET NULL,
        rule_id          TEXT   REFERENCES approval_rules (id) ON DELETE SET NULL,
        sender           TEXT,
        reason           TEXT,
        eula_accepted_by TEXT,
        created_at       BIGINT NOT NULL,
        created_by       TEXT,
        updated_at       BIGINT NOT NULL,
        updated_by       TEXT
    );
    CREATE UNIQUE INDEX ux_approvals_target ON approvals (update_id, (COALESCE(group_id, '')));
    CREATE INDEX ix_approvals_group ON approvals (group_id);
    CREATE INDEX ix_approvals_rollout ON approvals (rollout_id);
    CREATE INDEX ix_approvals_sender ON approvals (sender);

    CREATE TABLE approval_changes (
        group_id  TEXT   NOT NULL,
        update_id TEXT   NOT NULL,
        at        BIGINT NOT NULL,
        PRIMARY KEY (group_id, update_id)
    );

    CREATE TABLE approval_history (
        id         TEXT   NOT NULL PRIMARY KEY,
        at         BIGINT NOT NULL,
        update_id  TEXT   NOT NULL,
        group_id   TEXT,
        action     TEXT   NOT NULL,
        deadline   BIGINT,
        rollout_id TEXT,
        rule_id    TEXT,
        comment    TEXT,
        actor      TEXT   NOT NULL
    );
    CREATE INDEX ix_approval_history_group ON approval_history (group_id, at);

    CREATE TABLE maintenance_windows (
        id               TEXT    NOT NULL PRIMARY KEY,
        group_id         TEXT    NOT NULL REFERENCES computer_groups (id) ON DELETE CASCADE,
        days             INTEGER NOT NULL,
        week_of_month    INTEGER,
        start_minute     INTEGER NOT NULL,
        duration_minutes INTEGER NOT NULL,
        time_zone        TEXT    NOT NULL,
        created_at       BIGINT  NOT NULL,
        updated_at       BIGINT  NOT NULL,
        updated_by       TEXT,
        version          INTEGER NOT NULL
    );
    CREATE INDEX ix_maintenance_windows_group ON maintenance_windows (group_id);

    CREATE TABLE maintenance_blackouts (
        id         TEXT    NOT NULL PRIMARY KEY,
        group_id   TEXT    REFERENCES computer_groups (id) ON DELETE CASCADE,
        starts_at  BIGINT  NOT NULL,
        ends_at    BIGINT  NOT NULL,
        reason     TEXT,
        created_at BIGINT  NOT NULL,
        updated_at BIGINT  NOT NULL,
        updated_by TEXT,
        version    INTEGER NOT NULL
    );
    CREATE INDEX ix_maintenance_blackouts_group ON maintenance_blackouts (group_id);
    """);
