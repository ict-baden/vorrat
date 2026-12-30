// SPDX-License-Identifier: MIT
// Bausteine für Übersicht, Updates und Verteilung: Balken aus Abschnitten, Schweregrad, Entscheidung, Gruppenname, Kopierzeile.

import { t, h, fmt, icon, chip, copyButton, shownName, statusDot } from '../kit.js';
import { decisionOf, isKnown, needCount } from './updates-logic.js';

/** Zahl mit Rechnern: „14 Rechner“. */
export const computersText = (count) => t('updates.computers', { count });

/** Name einer Gruppe aus { group… } oder { groupName, groupNameKey }. */
export const groupName = (g) => shownName(g.groupName === undefined ? g : { name: g.groupName, nameKey: g.groupNameKey });

/**
 * Waagerechter Balken aus Abschnitten mit kleinen Lücken. Die Zahlen stehen für Screenreader im Namen des Bilds; sichtbar stehen sie daneben oder in
 * der Legende.
 * @param {Array<{id: string, tone: string, value: number, text?: string}>} parts text: fertige Beschriftung eines Abschnitts
 * @param {{size?: 'large', label?: string, max?: number}} [o] max: Wert der ganzen Breite, wenn mehrere Balken vergleichbar sein sollen
 */
export function segments(parts, o = {}) {
  const shown = parts.filter(p => p.value > 0);
  const sum = shown.reduce((a, p) => a + p.value, 0);
  const label = [o.label, ...shown.map(p => p.text).filter(Boolean)].filter(Boolean).join(', ');
  const bar = h('span', { class: ['segs', o.size && 'segs-' + o.size], role: 'img', 'aria-label': label || undefined, 'aria-hidden': label ? undefined : 'true' },
    shown.map(p => h('span', { class: ['seg', 'tone-' + p.tone], title: p.text, style: { flexGrow: p.value } })));
  if (o.max) bar.style.width = (100 * sum / o.max).toFixed(2) + '%';
  return bar;
}

/** Legende zu einem Balken: Marke, Zahl, Wort. Abschnitte ohne Wert fehlen. href je Abschnitt macht ihn zum Verweis. */
export function legend(parts) {
  return h('ul', { class: 'seg-legend' }, parts.filter(p => p.value > 0).map(p => {
    const body = [h('span', { class: ['dot', 'dot-' + p.tone], 'aria-hidden': 'true' }), h('strong', {}, fmt.integer(p.value)), h('span', {}, p.name)];
    return h('li', {}, p.href ? h('a', { href: p.href }, body) : body);
  }));
}

const SEVERITY = {
  critical: { tone: 'critical', icon: 'alert' }, important: { tone: 'warning', icon: 'chevronUp' }, moderate: { tone: undefined, icon: 'minus' }, low: { tone: undefined, icon: 'chevronDown' },
};

/** Schweregrad nach Microsoft mit Farbe, Symbol und Wort. Ohne Angabe ein blasser Strich, mit words ein ganzer Satzteil. */
export function severity(value, o = {}) {
  const s = SEVERITY[value];
  if (s) return chip(t('reports.severity.' + value), { tone: s.tone, icon: s.icon, className: 'severity', title: t('updates.severityHint.' + value) });
  return o.words ? h('span', { class: 'muted' }, t('updates.severityNone')) : null;
}

/** Entscheidung: freigegeben, für einige Gruppen, abgelehnt, offen. */
export function decision(u) {
  const d = decisionOf(u.approvals, u);
  if (!d) return null;
  return statusDot(d.tone, d.id === 'partly' ? t('updates.decision.partly', { count: u.approvals.approvedGroups }) : t('updates.decision.' + d.id));
}

/** „61 Rechner“ oder in Worten, dass es niemand braucht oder noch niemand gemeldet hat. */
export function need(u) {
  const c = u.computers?.counts;
  if (!c) return null;
  const n = needCount(c);
  if (!n) return h('span', { class: 'muted' }, t(isKnown(c) ? 'updates.needNone' : 'updates.needUnknown'));
  return h('span', { class: 'need' }, h('strong', {}, computersText(n)), c.failed ? h('span', { class: 'need-failed' }, icon('alert', { size: 13 }), t('updates.withErrors', { count: c.failed })) : null);
}

/** Text zum Abtippen oder Kopieren, etwa eine Adresse, die ohne Internet niemand öffnen kann. */
export function copyLine(text) {
  return h('span', { class: 'copy-line' }, h('code', {}, text), copyButton(text));
}

/** Kurzer Name eines Updates: „KB5990200“ oder der Titel. */
export const shortName = (u) => (u.kb ? 'KB' + u.kb : u.title || t('updates.unnamed'));

/** Titel ohne die Artikelnummer am Ende, die daneben steht: „… (KB5990200) (26200.8050)“ wird kürzer. */
export function plainTitle(u) {
  const title = u.title || t('updates.unnamed');
  return u.kb ? title.replace(new RegExp('\\s*\\(KB' + u.kb + '\\)'), '') : title;
}

/** Kleine Liste von Updates für Dialoge: die ersten, dann „und n weitere“. */
export function updateNames(items, max = 4) {
  return h('ul', { class: 'upd-names' }, items.slice(0, max).map(u => h('li', {}, icon('updates', { size: 15 }), h('span', {}, u.title || shortName(u)))),
    items.length > max ? h('li', { class: 'muted' }, t('updates.andMore', { count: items.length - max })) : null);
}
