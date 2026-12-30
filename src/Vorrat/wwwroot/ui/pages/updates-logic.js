// SPDX-License-Identifier: MIT
// Updates: reine Hilfen ohne DOM – Schnellfilter, Zählungen, Größe zum Laden, Entscheidung. Geprüft in tests/ui/updates.test.mjs.

const DAY = 86_400_000;

/** So lange gilt ein Update als neu: Microsoft veröffentlicht einmal im Monat. */
export const NEW_DAYS = 30;

/** Schweregrade in ihrer Reihenfolge; null: Microsoft nennt keinen. */
export const SEVERITIES = ['critical', 'important', 'moderate', 'low'];

/** Zustände, in denen ein Rechner das Update noch braucht. */
const OPEN_STATES = ['needed', 'downloaded', 'installedPendingRestart', 'failed'];

const CURRENT = { 'filter.superseded': 'false', 'filter.expired': 'false' };

/**
 * Schnellfilter der Liste. Ersetzte und zurückgezogene Updates zeigt nur „ersetzt“: Für sie ist nichts mehr zu tun.
 * query(now) liefert die Abfrage der API.
 */
export const QUICK = [
  { id: 'current', icon: 'updates', query: () => CURRENT },
  { id: 'new', icon: 'star', query: (now = Date.now()) => ({ ...CURRENT, 'filter.importedAt': '>=' + new Date(now - NEW_DAYS * DAY).toISOString() }) },
  { id: 'needed', icon: 'monitor', query: () => ({ ...CURRENT, 'filter.computerState': OPEN_STATES.join(',') }) },
  { id: 'critical', icon: 'alert', query: () => ({ ...CURRENT, 'filter.severity': 'critical' }) },
  { id: 'undecided', icon: 'help', query: () => ({ ...CURRENT, 'filter.decision': 'undecided,detectOnly' }) },
  { id: 'declined', icon: 'block', query: () => ({ 'filter.decision': 'declined' }) },
  { id: 'superseded', icon: 'history', query: () => ({ 'filter.superseded': 'true' }) },
];

/** Schnellfilter zu einer Kennung aus der Adresse; Unbekanntes gilt als „alle aktuellen“. */
export const quickOf = (id) => QUICK.find(x => x.id === id) || QUICK[0];

/**
 * Verbindet zwei Abfragen. Steht derselbe Filter in beiden, gelten beide (die API nimmt einen Filter mehrfach).
 * @param {Record<string, any>} a
 * @param {Record<string, any>} b
 */
export function mergeQuery(a, b) {
  const out = { ...a };
  for (const [k, v] of Object.entries(b)) out[k] = k in out && k.startsWith('filter.') ? [out[k], v].flat() : v;
  return out;
}

/** Rechner, denen das Update noch fehlt, auch die mit einem Fehler. */
export const needCount = (counts) => (counts ? OPEN_STATES.reduce((sum, k) => sum + (counts[k] || 0), 0) : 0);

/** Hat schon ein Rechner gemeldet, ob das Update zu ihm passt? */
export const isKnown = (counts) => !!counts && needCount(counts) + (counts.installed || 0) + (counts.notApplicable || 0) > 0;

/**
 * Abschnitte für den Balken: installiert, fehlt noch, mit Fehler, noch nicht gemeldet. Rechner, zu denen es nicht passt, fehlen hier.
 * @param {object} counts
 */
export function parts(counts) {
  const c = counts || {};
  return [
    { id: 'installed', tone: 'good', value: c.installed || 0 },
    { id: 'open', tone: 'warning', value: (c.needed || 0) + (c.downloaded || 0) + (c.installedPendingRestart || 0) },
    { id: 'failed', tone: 'critical', value: c.failed || 0 },
    { id: 'unknown', tone: 'off', value: c.unknown || 0 },
  ];
}

/**
 * Was der Server für diese Updates noch laden muss.
 * @param {object[]} items Updates aus Liste oder Einzelansicht
 * @returns {{total: number, open: number}} Bytes; ohne Angaben zu den Dateien gilt alles als offen
 */
export function downloadSize(items) {
  let total = 0;
  let open = 0;
  for (const u of items) {
    const all = u.content?.totalBytes ?? u.size ?? 0;
    total += all;
    open += Math.max(0, all - (u.content?.readyBytes ?? 0));
  }
  return { total, open };
}

/**
 * Entscheidung zu einem Update als Zustand für die Anzeige.
 * @param {{summary: string, approvedGroups: number}|null} approvals
 * @param {{superseded?: boolean, deployable?: boolean, expired?: boolean}} [u]
 * @returns {{id: 'approved'|'partly'|'declined'|'undecided'|'withdrawn'|'unusable', tone: string}|null}
 */
export function decisionOf(approvals, u = {}) {
  if (approvals?.summary === 'declined') return { id: 'declined', tone: 'off' };
  if (u.expired) return { id: 'withdrawn', tone: 'off' };
  if (approvals?.summary === 'approved') return { id: 'approved', tone: 'good' };
  if (approvals?.summary === 'partlyApproved') return { id: 'partly', tone: 'busy' };
  if (u.deployable === false) return { id: 'unusable', tone: 'off' };
  return approvals ? { id: 'undecided', tone: 'unknown' } : null;
}

/** Teilt eine Auswahl: was sich freigeben lässt, was abgelehnt ist und was nicht mehr angeboten werden kann. */
export function splitForApproval(items) {
  return {
    ready: items.filter(u => u.deployable !== false && u.approvals?.summary !== 'declined'),
    declined: items.filter(u => u.deployable !== false && u.approvals?.summary === 'declined'),
    unusable: items.filter(u => u.deployable === false),
  };
}

/** Adresse des Artikels bei Microsoft, zum Kopieren: Der Server und dieser Rechner haben vielleicht kein Internet. */
export const articleUrl = (u) => u.moreInfoUrl || (u.kb ? 'https://support.microsoft.com/help/' + u.kb : null);

/** Der neueste Nachfolger: Microsoft nennt oft die ganze Kette. Titel beginnen mit Jahr und Monat; sonst gilt die Reihenfolge des Servers. */
export function newestOf(refs) {
  const usable = (refs || []).filter(r => !r.expired);
  const list = usable.length ? usable : refs || [];
  const month = (r) => /^\d{4}-\d{2}/.exec(r.title || '')?.[0] || '';
  return list.reduce((best, r) => (!best || month(r) > month(best) ? r : best), null);
}

/** Letzter Augenblick eines Tages (JJJJ-MM-TT) in der Zeit dieses Rechners als ISO-Text: „Frist am 12.“ heißt bis zum Ende des 12. */
export function endOfDay(day) {
  const [y, m, d] = day.split('-').map(Number);
  return new Date(y, m - 1, d, 23, 59, 0).toISOString();
}
