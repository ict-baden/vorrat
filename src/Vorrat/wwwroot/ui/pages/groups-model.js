// SPDX-License-Identifier: MIT
// Rechnen mit Wartungsfenstern (ohne DOM, geprüft in tests/ui/plant.test.mjs). Ein Fenster im Editor:
// { key, id?, version?, days: ['saturday'], start: 1320, duration: 480, weekOfMonth: null, timeZone }; Zeiten in Minuten nach der Uhr an der Wand.

/** Wochentage ab Montag, wie die API sie nennt. */
export const DAYS = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'];
export const DAY = 24 * 60;
export const WEEK = 7 * DAY;
/** Kürzestes Fenster des Servers. */
export const SHORTEST = 15;

const mod = (a, n) => ((a % n) + n) % n;

/** „22:30“ → 1350, sonst null. */
export function minutesOf(clock) {
  const m = /^([01]?\d|2[0-3]):([0-5]\d)$/.exec(String(clock ?? '').trim());
  return m ? Number(m[1]) * 60 + Number(m[2]) : null;
}

/** 1350 → „22:30“; auch über Mitternacht hinaus. */
export function clockOf(minutes) {
  const m = mod(Math.round(minutes), DAY);
  return String(Math.floor(m / 60)).padStart(2, '0') + ':' + String(m % 60).padStart(2, '0');
}

const inOrder = (days) => DAYS.filter(d => days.includes(d));

/** Fenster der API → Fenster des Editors. */
export function toDraft(w) {
  return { key: w.id, id: w.id, version: w.version, days: inOrder(w.days), start: minutesOf(w.start) ?? 0, duration: w.durationMinutes, weekOfMonth: w.weekOfMonth ?? null, timeZone: w.timeZone };
}

/** Fenster des Editors → Angaben für die API. */
export function toInput(w) {
  return { days: w.days, start: clockOf(w.start), durationMinutes: w.duration, weekOfMonth: w.weekOfMonth, timeZone: w.timeZone };
}

/** Wie viele Tage nach dem Beginn es endet. Ein Ende um Mitternacht gehört noch zum Tag davor. */
export function endOffset(w) {
  return Math.ceil((w.start + w.duration) / DAY) - 1;
}

/** Länge aus Beginn, Ende und Tagen dazwischen; null, wenn das Ende nicht nach dem Beginn liegt oder es länger als eine Woche dauert. */
export function durationOf(start, end, offset) {
  const d = (end === 0 ? DAY : end) + offset * DAY - start;
  return d >= SHORTEST && d <= WEEK ? d : null;
}

/**
 * Stücke eines Fensters für die Wochenansicht: je Kalendertag eines, über das Ende der Woche hinaus vorn weiter.
 * @returns {Array<{day: number, from: number, to: number, origin: string, first: boolean, last: boolean}>} day: 0 = Montag
 */
export function segments(w) {
  const out = [];
  for (const origin of w.days) {
    let at = DAYS.indexOf(origin) * DAY + w.start;
    let left = Math.min(w.duration, WEEK);
    let first = true;
    while (left > 0) {
      const from = mod(at, DAY);
      const part = Math.min(left, DAY - from);
      left -= part;
      out.push({ day: mod(Math.floor(at / DAY), 7), from, to: from + part, origin, first, last: left === 0 });
      at += part;
      first = false;
    }
  }
  return out;
}

/** Verschiebt ein Fenster um Tage und Minuten; über Mitternacht wandern alle Tage mit. */
export function shift(w, days, minutes) {
  const at = w.start + minutes;
  const over = Math.floor(at / DAY);
  return { ...w, start: mod(at, DAY), days: inOrder(w.days.map(d => DAYS[mod(DAYS.indexOf(d) + days + over, 7)])) };
}

/** Ändert Beginn (edge „start“) oder Ende eines Fensters um Minuten; bleibt zwischen kürzester Länge und einer Woche. */
export function resize(w, edge, minutes) {
  if (edge === 'end') return { ...w, duration: Math.min(WEEK, Math.max(SHORTEST, w.duration + minutes)) };
  const by = Math.min(w.duration - SHORTEST, Math.max(w.duration - WEEK, minutes));
  return { ...shift(w, 0, by), duration: w.duration - by };
}

/** Fenster aus einem Aufziehen von a nach b, beide in Minuten seit Montag 0 Uhr. */
export function fromDrag(a, b, step = 30) {
  const from = Math.floor(Math.min(a, b) / step) * step;
  const to = Math.min(from + WEEK, Math.max(from + step, Math.ceil(Math.max(a, b) / step) * step));
  return { days: [DAYS[mod(Math.floor(from / DAY), 7)]], start: mod(from, DAY), duration: to - from };
}

/** Wie sich die Tage zusammenfassen lassen: „daily“, „weekdays“ oder „some“. */
export function dayKind(days) {
  const has = new Set(days);
  if (has.size === 7) return 'daily';
  return has.size === 5 && !has.has('saturday') && !has.has('sunday') ? 'weekdays' : 'some';
}

/** Was sich gegenüber dem gespeicherten Stand geändert hat. */
export function changesOf(saved, draft) {
  const same = (a, b) => JSON.stringify(toInput(a)) === JSON.stringify(toInput(b));
  return {
    create: draft.filter(w => !w.id),
    update: draft.filter(w => w.id && saved.some(s => s.id === w.id && !same(s, w))),
    remove: saved.filter(s => !draft.some(w => w.id === s.id)),
  };
}

/** Fällt eine wöchentliche oder tägliche Uhrzeit in ein Fenster? Ohne Fenster immer. day: Name oder null für täglich. */
export function fits(windows, day, hour) {
  if (!windows.length) return true;
  const open = (d) => windows.some(w => segments(w).some(s => s.day === d && s.from <= hour * 60 && hour * 60 < s.to));
  return day ? open(DAYS.indexOf(day)) : DAYS.some((_, i) => open(i));
}

/** Reihenfolge der Tage in der Ansicht. first: 1 = Montag … 7 = Sonntag. */
export function weekOrder(first = 1) {
  return DAYS.map((_, i) => mod(i + first - 1, 7));
}

/** Minute der Woche zu einem Zeitpunkt in einer Zeitzone. */
export function weekMinute(at, timeZone) {
  const p = Object.fromEntries(new Intl.DateTimeFormat('en-GB', { timeZone, weekday: 'long', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).formatToParts(at).map(x => [x.type, x.value]));
  return DAYS.indexOf(p.weekday.toLowerCase()) * DAY + Number(p.hour) * 60 + Number(p.minute);
}

/**
 * Die nächsten Termine einer Gruppe, auch die, die wegen einer Sperrzeit ausfallen.
 * @param {{group: {id: string}, openings: Array<{start: string, end: string}>, blocked?: Array<{start: string, end: string}>}} m Gruppe aus GET /maintenance
 * @param {Array<{groupId: string|null, startsAt: string, endsAt: string, reason: string|null}>} blackouts
 * @param {number} [now]
 * @returns {Array<{start: string, end: string, blackout: object|null, open: boolean}>} blackout: die Sperrzeit, wegen der das Fenster ausfällt; open: gerade offen
 */
export function dates(m, blackouts, now = Date.now()) {
  const ms = (v) => new Date(v).getTime();
  const meets = (a, from, to) => ms(a.start) < ms(to) && ms(a.end) > ms(from);
  const own = blackouts.filter(b => !b.groupId || b.groupId === m.group.id);
  return [
    ...m.openings.map(o => ({ start: o.start, end: o.end, blackout: null, open: ms(o.start) <= now })),
    ...(m.blocked || []).filter(s => !m.openings.some(o => meets(s, o.start, o.end))).map(s => ({ start: s.start, end: s.end, blackout: own.find(b => meets(s, b.startsAt, b.endsAt)) || {}, open: false })),
  ].filter(x => ms(x.end) > now).sort((a, b) => ms(a.start) - ms(b.start));
}

/**
 * Wie weit offene Verteilungen für eine Gruppe sind: waits (kommt noch), paused (steht vorher still), here (freigegeben), stopped (steht hier still).
 * @param {Array<{state: string, wave: string, waves: object[]}>} rollouts laufende und angehaltene aus GET /rollouts
 * @param {string|null} wave Welle der Gruppe
 */
export function arrivals(rollouts, wave) {
  const out = [];
  for (const rollout of wave ? rollouts : []) {
    const own = rollout.waves.find(w => w.wave === wave);
    if (!own || own.finishedAt) continue;
    const paused = rollout.state === 'paused';
    out.push({ rollout, state: !own.startedAt ? (paused ? 'paused' : 'waits') : paused && rollout.wave === wave ? 'stopped' : 'here' });
  }
  return out;
}
