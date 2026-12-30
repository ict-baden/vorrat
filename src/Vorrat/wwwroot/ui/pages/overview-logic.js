// SPDX-License-Identifier: MIT
// Übersicht: reine Hilfen ohne DOM – Aufgaben des Tages, erste Schritte, Wartungsfenster. Geprüft in tests/ui/updates.test.mjs.

/** Ab dieser Zeit ohne gelungenen Abgleich fragt die Übersicht nach. */
const SYNC_LATE = 3 * 86_400_000;

/** In einem Satz: alles aktuell, fast alles, es fehlt etwas oder viel. */
export function verdict(total) {
  if (!total.computers) return 'none';
  if (total.current === total.computers) return 'all';
  return (total.percent ?? 0) >= 80 ? 'most' : (total.percent ?? 0) >= 50 ? 'some' : 'few';
}

/** Ist noch nichts eingerichtet, sagt ein Anteil nichts: ohne Rechner oder ohne eine einzige Freigabe. */
export const isFirstRun = (status) => !status.total.computers || status.groups.every(g => !g.approved);

/**
 * Die drei Schritte bis zum ersten Update. now ist der erste offene.
 * @param {{status: object, sync: object|null, updates: number|null}} d sync: GET /sync oder null ohne Recht; updates: Zahl der Updates im Katalog
 * @returns {Array<{id: 'fetch'|'connect'|'approve', done: boolean, now: boolean, offline: boolean}>}
 */
export function firstSteps(d) {
  const offline = d.sync?.mode === 'offline';
  const steps = [
    { id: 'fetch', done: !!d.updates || !!d.sync?.lastSuccessAt, offline },
    { id: 'connect', done: d.status.total.computers > 0, offline: false },
    { id: 'approve', done: d.status.groups.some(g => g.approved > 0), offline: false },
  ];
  const now = steps.findIndex(s => !s.done);
  return steps.map((s, i) => ({ ...s, now: i === now }));
}

/**
 * Was heute Aufmerksamkeit braucht, das Dringendste zuerst. Fehlt ein Recht, sind die Angaben dazu null.
 * @param {{status: object, paused: object[], failed: object[], critical: number|null, content: object|null, sync: object|null}} d
 *   paused: angehaltene Verteilungen, failed: Rechner mit Fehlern (Namen), critical: kritische Updates ohne Entscheidung, die jemand braucht
 * @param {number} [now]
 * @returns {Array<{id: string, tone: 'critical'|'warning'|'info', icon: string, args: object, subject?: string}>}
 */
export function attention(d, now = Date.now()) {
  const out = [];
  const add = (id, tone, icon, args = {}, subject) => out.push({ id, tone, icon, args, ...(subject ? { subject } : {}) });
  const { total, attention: a } = d.status;
  for (const r of d.paused || []) {
    const wave = r.waves.find(w => w.wave === r.wave);
    add('paused.' + r.pausedReason, r.pausedReason === 'manual' ? 'warning' : 'critical', 'pause', { name: r.name, wave: r.wave, failed: wave?.computers?.failed ?? 0, max: r.maxFailed ?? 0, percent: r.minInstalledPercent ?? 0, installed: wave?.computers?.installed ?? 0, computers: wave?.computers?.relevant ?? 0 }, r.id);
  }
  if (['folderUnavailable', 'diskFull'].includes(d.content?.activity)) add('disk.' + d.content.activity, 'critical', 'package', { free: d.content.space.freeBytes, open: d.content.space.openBytes });
  else if (d.content && d.content.space.openBytes > d.content.space.freeBytes - d.content.space.reservedBytes) add('disk.tight', 'warning', 'package', { free: d.content.space.freeBytes, open: d.content.space.openBytes });
  if (total.failed) add('failed', 'critical', 'alert', { count: total.failed, names: (d.failed || []).map(c => c.name).slice(0, 3), more: Math.max(0, total.failed - Math.min(3, (d.failed || []).length)) });
  const critical = d.critical || 0;
  if (critical) add('critical', 'critical', 'shield', { count: critical, rest: Math.max(0, a.updatesToDecide - critical) });
  else if (a.updatesToDecide) add('undecided', 'info', 'updates', { count: a.updatesToDecide });
  const s = d.sync;
  if (s?.mode === 'online' && s.configured) {
    if (s.last?.state === 'failed') add('fetch.failed', 'warning', 'refresh', { at: s.last.finishedAt || s.last.startedAt });
    else if (s.lastSuccessAt && now - new Date(s.lastSuccessAt).getTime() > SYNC_LATE && !s.current) add('fetch.late', 'warning', 'refresh', { at: s.lastSuccessAt });
  }
  if (total.silent) add('silent', 'info', 'power', { count: total.silent });
  if (a.computersUnassigned) add('unassigned', 'info', 'group', { count: a.computersUnassigned });
  return out;
}

/**
 * Wartungsfenster für die Übersicht: jetzt offene, die nächsten und die Gruppen ohne Fenster.
 * @param {{groups: object[]}} m GET /maintenance
 * @param {number} [now]
 * @returns {{rows: Array<{group: object, start: string, end: string, open: boolean}>, always: object[], blocked: Array<{group: object, until: string|null}>}}
 */
export function nextWindows(m, now = Date.now()) {
  const rows = [];
  const always = [];
  const blocked = [];
  for (const g of m.groups) {
    if (!g.windows.length) { if (g.open) always.push(g.group); else blocked.push({ group: g.group, until: g.nextAt ?? null }); continue; }
    const next = g.openings.find(o => new Date(o.end).getTime() > now);
    if (next) rows.push({ group: g.group, start: next.start, end: next.end, open: new Date(next.start).getTime() <= now });
  }
  rows.sort((a, b) => (a.start < b.start ? -1 : a.start > b.start ? 1 : 0));
  return { rows, always, blocked };
}

/**
 * Punkte des Verlaufs: ein Wert je Tag, Tage ohne Aufzeichnung bleiben Lücken.
 * @param {Array<{day: string, total: {percent: number|null, computers: number}}>} items
 * @returns {Array<{day: string, time: number, percent: number|null, current: number, computers: number}>}
 */
export function trendPoints(items) {
  const time = (day) => { const [y, m, d] = day.split('-').map(Number); return Date.UTC(y, m - 1, d); };
  const out = [];
  for (const it of items) {
    const at = time(it.day);
    for (let last = out.at(-1)?.time; last != null && at - last > 86_400_000;) { last += 86_400_000; out.push({ day: new Date(last).toISOString().slice(0, 10), time: last, percent: null, current: 0, computers: 0 }); }
    out.push({ day: it.day, time: at, percent: it.total.percent, current: it.total.current, computers: it.total.computers });
  }
  return out;
}
