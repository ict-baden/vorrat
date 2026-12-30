// SPDX-License-Identifier: MIT
// Verteilung: reine Hilfen ohne DOM – Zustand der Wellen, Restzeit, Plan, Gruppen je Welle. Geprüft in tests/ui/rollouts.test.mjs.

const HOUR = 3_600_000;

/** Die Wellen von links nach rechts. */
export const WAVES = ['test', 'pilot', 'production'];

/** Felder der Tafel „Wellen und Gruppen“; leer: nimmt an keiner Verteilung teil. */
export const LANES = [null, ...WAVES];

/** Gruppe für neue Rechner; sie nimmt nie an einer Verteilung teil. */
export const UNASSIGNED = '00000000000000000000000000000001';

/** Läuft eine Verteilung noch oder ist sie angehalten? */
export const isOpen = (r) => r.state === 'running' || r.state === 'paused';

/**
 * Zustand einer Welle: done (vorbei), active (läuft), stopped (angehalten), upcoming (kommt noch), skipped (kommt nicht mehr, abgebrochen).
 * @param {{state: string, wave: string}} rollout
 * @param {{wave: string, startedAt?: string|null, finishedAt?: string|null}} wave
 */
export function waveState(rollout, wave) {
  if (wave.finishedAt || (rollout.state === 'finished' && wave.startedAt)) return 'done';
  if (rollout.state === 'cancelled') return 'skipped';
  if (!wave.startedAt) return rollout.state === 'finished' ? 'skipped' : 'upcoming';
  return rollout.state === 'paused' && rollout.wave === wave.wave ? 'stopped' : 'active';
}

/**
 * Restzeit bis zu einem Zeitpunkt, aufgerundet auf Minuten, in höchstens zwei Teilen.
 * @param {string|number|null|undefined} until
 * @param {number} [now]
 * @returns {{days: number, hours: number, minutes: number, over: boolean}|null}
 */
export function countdown(until, now = Date.now()) {
  if (until == null) return null;
  const ms = new Date(until).getTime() - now;
  if (Number.isNaN(ms)) return null;
  const total = Math.max(0, Math.ceil(ms / 60_000));
  return { days: Math.floor(total / 1440), hours: Math.floor(total / 60) % 24, minutes: total % 60, over: ms <= 0 };
}

/** Die zwei größten Teile einer Restzeit als [Einheit, Zahl], ohne Nullen: 3 Tage und 4 Stunden, 2 Stunden und 10 Minuten. */
export function restParts(c) {
  const units = [['day', c.days], ['hour', c.hours], ['minute', c.minutes]];
  const from = units.findIndex(([, n]) => n > 0);
  return from < 0 ? [['minute', 0]] : units.slice(from, from + 2).filter(([, n]) => n > 0);
}

/** Wie viel der Wartezeit schon um ist, in Prozent. Nach dem Fortsetzen beginnt sie neu, darum zählt das Ende und nicht der Beginn der Welle. */
export function waited(until, waitHours, now = Date.now()) {
  if (!waitHours) return 100;
  return Math.min(100, Math.max(0, 100 - 100 * (new Date(until).getTime() - now) / (waitHours * HOUR)));
}

/** Welche Welle nach dieser kommt, oder null. */
export function nextWave(rollout) {
  const i = rollout.waves.findIndex(w => w.wave === rollout.wave);
  return rollout.waves[i + 1] || null;
}

/** Vorgabe eines Plans, wie sie auch der Server nimmt: drei Tage je Welle, dann von selbst weiter. */
export const defaultPlan = () => ({ waves: WAVES.map(wave => ({ wave, automatic: true, waitHours: 72 })), minInstalledPercent: 80, maxFailed: 0, deadlineDays: null });

/** Tage und Stunden einer Wartezeit; ganze Tage zeigt das Formular als Tage. */
export const waitOf = (hours) => (hours % 24 === 0 ? { value: hours / 24, unit: 'days' } : { value: hours, unit: 'hours' });

/** Wartezeit in Stunden aus Zahl und Einheit. */
export const hoursOf = (value, unit) => Math.round(value * (unit === 'days' ? 24 : 1));

/** Früheste Dauer eines Plans in Stunden: die Wartezeiten aller Wellen mit Gruppen. */
export const planHours = (plan, waves = WAVES) => plan.waves.filter(w => waves.includes(w.wave)).reduce((sum, w) => sum + w.waitHours, 0);

/**
 * Gruppen je Feld der Tafel, in ihrer Reihenfolge.
 * @param {object[]} groups aus GET /computer-groups
 * @returns {Map<string|null, object[]>}
 */
export function lanes(groups) {
  const map = new Map(LANES.map(l => [l, []]));
  for (const g of [...groups].sort((a, b) => a.position - b.position)) (map.get(g.wave ?? null) || map.get(null)).push(g);
  return map;
}

/** Feld links (−1) oder rechts (+1) daneben; am Rand bleibt es dasselbe. */
export function laneBeside(wave, step) {
  const i = LANES.indexOf(wave ?? null);
  return LANES[Math.min(LANES.length - 1, Math.max(0, i + step))];
}

/** Laufende Verteilungen, deren Welle schon begonnen hat: Eine Gruppe, die dorthin kommt, installiert gleich mit. */
export const startedIn = (rollouts, wave) => (wave ? rollouts.filter(r => isOpen(r) && r.waves.some(w => w.wave === wave && w.startedAt)) : []);

/**
 * Bericht „11 von 14 fertig“ als Abschnitte für den Balken.
 * @param {{installed: number, failed: number, open: number}|null} c
 */
export const waveParts = (c) => [
  { id: 'installed', tone: 'good', value: c?.installed || 0 }, { id: 'open', tone: 'warning', value: c?.open || 0 }, { id: 'failed', tone: 'critical', value: c?.failed || 0 },
];
