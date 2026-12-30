// SPDX-License-Identifier: MIT
// Was die Seiten der Rechner, Gruppen, Anbindung und des Nachweises gemeinsam haben: Ring, Balken, Stand in Worten, Umziehen.

import { t, h, svg, api, can, seg, confirm, fmt, form, dialog, toast, statusDot, chip, getLanguage, shownName } from '../kit.js';
import { throwRest } from './security-users.js';
import { TONES, arcs, standingParts } from './computers-model.js';
import { segments } from './updates-common.js';

/** Zeitpunkt mit Wochentag, z. B. „Sa., 2. Jan., 22:00“; er bleibt in einer Zeile beisammen. */
export function dayTime(at) {
  return new Intl.DateTimeFormat(getLanguage(), { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).format(new Date(at)).replaceAll(' ', '\u00a0');
}

/** Stand eines Rechners als Punkt mit Text. */
export function standingDot(standing) {
  return standing ? statusDot(TONES[standing], t('reports.standing.' + standing)) : statusDot('unknown', t('reports.state.unknown'));
}

/** Kennzeichen der Welle, in der eine Gruppe Updates bekommt; ohne Welle null. */
export function waveChip(wave) {
  return wave ? chip(t('groups.wave.' + wave), { tone: 'accent', title: t('groups.wave.' + wave + '.help') }) : null;
}

/** Farbe zum Anteil: alles aktuell grün, sonst nach dem Dringendsten. */
export function toneOf(counts) {
  if (!counts?.computers) return 'off';
  return counts.failed ? 'critical' : counts.behind || counts.silent ? 'warning' : 'good';
}

/** Stände mit Namen und Beschriftung, für segments() und legend(). */
export const standings = (counts) => standingParts(counts).map(p => ({ ...p, name: t('reports.standing.' + p.id), text: t('groups.count.' + p.id, { count: p.value }) }));

/** Rechner, die als aktuell zählen: ohne solche, für die gar nichts freigegeben ist. */
export const upToDate = (counts) => counts.current - (counts.nothingApproved || 0);

/** Satz zu Rechnern, denen etwas fehlt, worüber niemand entschieden hat; der Anteil zählt sie nicht. Sonst null. */
export function undecidedNote(counts) {
  if (!counts.undecided) return null;
  return h('p', { class: 'muted' }, t('reports.undecided', { count: counts.undecided }), ' ', can('updates.view') ? h('a', { href: '#/updates?zeige=undecided&zustand=needed' }, t('updates.show')) : null);
}

/** Balken aus den vier Ständen; die Zahlen nennt der Text daneben, für Screenreader stehen sie im Balken. */
export const standingBar = (counts, label) => segments(standings(counts), { label });

/**
 * Ring mit dem Anteil aktueller Rechner, die übrigen Stände als eigene Bögen.
 * @param {{computers: number, percent: number|null}} counts
 * @param {{size?: number, sub?: string}} [o] sub: fertiger Text unter der Zahl
 */
export function ring(counts, o = {}) {
  const size = o.size || 96;
  const r = 42;
  const around = 2 * Math.PI * r;
  return svg('svg', { class: 'share-ring', viewBox: '0 0 100 100', width: size, height: size, role: 'img', 'aria-label': t('computers.ring', { current: counts.current || 0, count: counts.computers || 0 }) },
    svg('circle', { class: 'share-base', cx: 50, cy: 50, r }),
    svg('g', { transform: 'rotate(-90 50 50)' }, arcs(standingParts(counts), around, { gap: 2.6, min: 3.4 }).map(p => svg('circle', { class: 'share-arc tone-' + p.tone, cx: 50, cy: 50, r, 'stroke-dasharray': `${p.length.toFixed(2)} ${(around - p.length).toFixed(2)}`, 'stroke-dashoffset': (-p.from).toFixed(2) }))),
    svg('text', { x: 50, y: o.sub ? 46 : 50.5, class: 'share-text', 'text-anchor': 'middle', 'dominant-baseline': 'central' }, counts.percent == null ? '–' : fmt.percent(counts.percent / 100)),
    o.sub ? svg('text', { x: 50, y: 65.5, class: 'share-sub', 'text-anchor': 'middle' }, o.sub) : null);
}

/** Gruppen als Auswahl; die Welle steht dabei. */
export const groupOptions = (groups) => groups.map(g => ({ value: g.id, text: shownName(g), helpText: g.wave ? t('groups.wave.' + g.wave) : undefined }));

/**
 * Fragt nach der Zielgruppe und ordnet Rechner zu. Der Dialog sagt vorher, was sich für sie ändert.
 * @param {Array<{id: string, name: string, group?: object}>} rows
 * @returns {Promise<boolean|null>} true, wenn umgezogen
 */
export async function moveComputers(rows) {
  try {
    const groups = (await api.get('/computer-groups')).items;
    const only = rows.length === 1 ? rows[0].group?.id : null;
    const f = form({ fields: [{ name: 'groupId', type: 'select', label: 'computers.move.to', options: groupOptions(groups.filter(g => g.id !== only)) }] });
    const r = await dialog({
      title: rows.length === 1 ? t('computers.move.one', { name: rows[0].name }) : t('computers.move.many', { count: rows.length }), icon: 'group',
      body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('computers.move.text')), f),
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'computers.move', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        try { await api.post('/computers/assign', { ids: rows.map(x => x.id), groupId: v.values.groupId }); } catch (e) { return throwRest(f, e); }
        return groups.find(g => g.id === v.values.groupId);
      } }],
    }).closed;
    if (!r) return null;
    toast(t('computers.move.done', { count: rows.length, group: shownName(r) }), 'success');
    return true;
  } catch (e) { toast(e); return null; }
}

/** Fragt nach und löscht Rechner. Was gelöscht wird und was danach passiert, steht in der Frage. */
export async function deleteComputer(c) {
  if (!await confirm({ title: t('computers.delete.one', { name: c.name }), text: t('computers.delete.text'), confirmLabel: 'ui.common.delete', danger: true })) return false;
  try { await api.del('/computers/' + seg(c.id)); } catch (e) { toast(e); return false; }
  toast(t('computers.delete.done', { name: c.name }), 'success');
  return true;
}
