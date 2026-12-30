// SPDX-License-Identifier: MIT
// Alle Seiten der Oberfläche. Ein Modul trägt hier seine Dateien ein; die Datei liefert als Vorgabe eine Seite oder eine Liste
// (Beispiel in KIT.md). Beim Laden meldet sie auch Kacheln, Suchquellen und Befehle an.

import overview from './pages/overview.js';
import updates from './pages/updates.js';
import rollouts from './pages/rollouts.js';
import rules from './pages/rules.js';
import computers from './pages/computers.js';
import computerGroups from './pages/groups.js';
import connect from './pages/connect.js';
import reports from './pages/reports.js';
import account from './pages/security-account.js';
import users from './pages/security-users.js';
import groups from './pages/security-groups.js';
import roles from './pages/security-roles.js';
import sessions from './pages/security-sessions.js';
import apiClients from './pages/security-api-clients.js';
import providers from './pages/security-providers.js';
import audit from './pages/audit.js';
import settings from './pages/operations-settings.js';
import events from './pages/operations-events.js';
import alerts from './pages/operations-alerts.js';
import alertHistory from './pages/operations-alert-history.js';
import mail from './pages/operations-mail.js';
import announcements from './pages/operations-announcements.js';
import tasks from './pages/operations-tasks.js';
import backup from './pages/operations-backup.js';
import system from './pages/operations-system.js';
import about from './pages/about.js';
import sync from './pages/sync.js';
import syncSelection from './pages/sync-selection.js';
import content from './pages/content.js';
import transfer from './pages/transfer.js';
import transferExport from './pages/transfer-export.js';
import transferImport from './pages/transfer-import.js';
import transferPackage from './pages/transfer-package.js';
import transferPeers from './pages/transfer-peers.js';
import setupNext from './pages/setup-next.js';

/** Bereiche der Seitenleiste in ihrer Reihenfolge (ARCHITEKTUR.md Abschnitt 6). Bereiche ohne sichtbare Seite erscheinen nicht. */
export const SECTIONS = [
  { id: 'overview', label: 'ui.nav.overview', icon: 'home' },
  { id: 'updates', label: 'ui.nav.updates', icon: 'updates' },
  { id: 'rollouts', label: 'ui.nav.rollouts', icon: 'rollout' },
  { id: 'computers', label: 'ui.nav.computers', icon: 'monitor' },
  { id: 'sync', label: 'ui.nav.sync', icon: 'refresh' },
  { id: 'transfer', label: 'ui.nav.transfer', icon: 'package' },
  { id: 'reports', label: 'ui.nav.reports', icon: 'report' },
  { id: 'connect', label: 'ui.nav.connect', icon: 'link' },
  { id: 'users', label: 'ui.nav.users', icon: 'users' },
  { id: 'operations', label: 'ui.nav.operations', icon: 'settings' },
];

/** Alle Seiten. */
export const PAGES = [
  overview, updates, rollouts, rules, computers, computerGroups, connect, reports, account, users, groups, roles, sessions, apiClients, providers, audit, settings, events, alerts, alertHistory, mail, announcements, tasks, backup, system, about,
  sync, syncSelection, content, transfer, transferExport, transferImport, transferPackage, transferPeers, setupNext,
].flat();
