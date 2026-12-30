// SPDX-License-Identifier: MIT
// Reine Hilfen für die Seiten der Rechner (ohne DOM, geprüft in tests/ui/plant.test.mjs).

/** Wie aktuell ein Rechner ist (docs/api-reports.md), überall in dieser Reihenfolge: Ring, Balken, Legende, Filter. */
export const STANDINGS = ['current', 'behind', 'failed', 'silent'];

/** Farbe eines Stands für statusDot(), Karten und Balken. */
export const TONES = { current: 'good', behind: 'warning', failed: 'critical', silent: 'off' };

/** Symbol eines Stands. */
export const STANDING_ICONS = { current: 'success', behind: 'clock', failed: 'error', silent: 'power' };

/** Name von Windows ohne den Hersteller: „Windows 11 Pro“. */
export function osName(os) {
  return String(os || '').replace(/^Microsoft\s+/i, '').trim();
}

/**
 * Ordnet die Updates eines Rechners nach dem, was als Nächstes geschieht. Freigegeben ist, was in reasons steht; ohne reasons (Recht fehlt)
 * bleibt offen, ob etwas freigegeben ist.
 * @param {Array<{id: string, state: string}>} items
 * @param {Map<string, {reason: string}>|null} reasons was für die Gruppe des Rechners gilt
 */
export function sortUpdates(items, reasons) {
  const out = { failed: [], restart: [], coming: [], undecided: [], installed: [] };
  for (const u of items) {
    if (u.state === 'failed') out.failed.push(u);
    else if (u.state === 'installedPendingRestart') out.restart.push(u);
    else if (u.state === 'installed') out.installed.push(u);
    else if (u.state === 'needed' || u.state === 'downloaded') (reasons && !(reasons.has(u.id) && reasons.get(u.id).reason !== 'detectOnly') ? out.undecided : out.coming).push(u);
  }
  return out;
}

/** Stände als Abschnitte für Ring und Balken. Rechner, für die gar nichts freigegeben ist, zählen nicht als aktuell und stehen für sich. */
export function standingParts(counts) {
  const nothing = counts?.nothingApproved || 0;
  return [...STANDINGS.map(id => ({ id, tone: TONES[id], value: (counts?.[id] || 0) - (id === 'current' ? nothing : 0) })), { id: 'nothing', tone: 'off', value: nothing }];
}

/**
 * Bögen eines Rings aus Abschnitten. Auch ein einzelner Rechner von tausend bleibt sichtbar (min), dafür geben die großen etwas ab.
 * @param {Array<{id: string, tone: string, value: number}>} parts
 * @param {number} length Umfang
 * @param {{gap?: number, min?: number}} [o] gap: Lücke zwischen den Bögen
 * @returns {Array<{id: string, tone: string, value: number, from: number, length: number}>}
 */
export function arcs(parts, length, o = {}) {
  const shown = parts.filter(p => p.value > 0);
  const total = shown.reduce((a, p) => a + p.value, 0);
  if (!total) return [];
  const gap = shown.length > 1 ? o.gap ?? 4 : 0;
  const min = o.min ?? 6;
  const room = length - gap * shown.length;
  const raw = shown.map(p => Math.max(min, room * p.value / total));
  const over = raw.reduce((a, b) => a + b, 0) - room;
  const large = raw.reduce((a, b) => a + (b > min ? b - min : 0), 0);
  let from = 0;
  return shown.map((p, i) => {
    const size = raw[i] > min && large ? raw[i] - over * (raw[i] - min) / large : raw[i];
    const arc = { ...p, from, length: size };
    from += size + gap;
    return arc;
  });
}

/** Gleiches Ereignis hintereinander zusammenfassen: Viele Rechner melden dasselbe Update mehrmals am Tag. */
export function foldEvents(events) {
  const out = [];
  for (const e of events) {
    const last = out.at(-1);
    if (last && last.type === e.type && last.update?.id === e.update?.id && last.error?.code === e.error?.code) { last.times++; last.since = e.at; } else out.push({ ...e, times: 1, since: e.at });
  }
  return out;
}
