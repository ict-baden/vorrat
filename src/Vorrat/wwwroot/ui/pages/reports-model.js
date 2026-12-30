// SPDX-License-Identifier: MIT
// Reine Hilfen für den Nachweis (ohne DOM, geprüft in tests/ui/plant.test.mjs).

import { isoDay, parseDay } from '../util.js';

/** Zeiträume zur Auswahl. */
export const RANGES = ['thisMonth', 'lastMonth', 'thisQuarter', 'lastQuarter', 'custom'];
/** Längster Zeitraum des Servers. */
export const MAX_DAYS = 366;

/**
 * Erster und letzter Tag eines Zeitraums.
 * @param {string} id aus RANGES, ohne „custom“
 * @param {Date} [now]
 * @returns {{from: string, to: string}|null} Tage wie „2026-12-01“
 */
export function rangeOf(id, now = new Date()) {
  const day = (y, m, d) => isoDay(new Date(y, m, d));
  const [y, m, d] = [now.getFullYear(), now.getMonth(), now.getDate()];
  switch (id) {
    case 'thisMonth': return { from: day(y, m, 1), to: day(y, m, d) };
    case 'lastMonth': return { from: day(y, m - 1, 1), to: day(y, m, 0) };
    case 'lastQuarter': { const q = Math.floor(m / 3) * 3; return { from: day(y, q - 3, 1), to: day(y, q, 0) }; }
    case 'thisQuarter': return { from: day(y, Math.floor(m / 3) * 3, 1), to: day(y, m, d) };
    default: return null;
  }
}

/** Welcher feste Zeitraum passt zu diesen Tagen? Sonst „custom“. */
export function rangeName(from, to, now = new Date()) {
  return RANGES.find(id => { const r = rangeOf(id, now); return r && r.from === from && r.to === to; }) || 'custom';
}

/** Fehler eines eigenen Zeitraums als Sprachschlüssel oder null. */
export function rangeError(from, to) {
  const [a, b] = [parseDay(from), parseDay(to)];
  if (!a || !b) return { key: 'ui.form.errDate' };
  if (b < a) return { key: 'reports.endBeforeStart' };
  return Math.round((b.getTime() - a.getTime()) / 86_400_000) >= MAX_DAYS ? { key: 'reports.tooLong', args: { max: MAX_DAYS } } : null;
}

/** Punkte einer Linie „Anteil aktuell je Tag“ für ein SVG der angegebenen Größe; Tage ohne Rechner fehlen. */
export function trendPoints(days, from, to, width, height) {
  const [a, b] = [parseDay(from).getTime(), parseDay(to).getTime()];
  const span = Math.max(1, b - a);
  return days.filter(d => d.total.percent != null).map(d => ({ x: Math.round((parseDay(d.day).getTime() - a) / span * width * 10) / 10, y: Math.round((1 - d.total.percent / 100) * height * 10) / 10, day: d.day, percent: d.total.percent }));
}

/**
 * Stand am letzten Tag eines vergangenen Zeitraums. Die Auswertung selbst kennt nur den Stand von jetzt; wie es damals war, steht in der Aufzeichnung je Tag.
 * @param {{days: Array<{day: string, total: object}>, to: string}} e
 * @returns {{day: string, counts: object}|null} null ohne Aufzeichnung
 */
export function atEnd(e) {
  const last = e.days.filter(d => d.day <= e.to && d.total.computers).at(-1);
  return last ? { day: last.day, counts: last.total } : null;
}
