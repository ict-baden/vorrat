// SPDX-License-Identifier: MIT
// Rechner, auf denen Updates gescheitert sind, mit der Erklärung von Windows in ganzen Sätzen. Für die Einzelansicht eines Updates und angehaltene
// Verteilungen.

import { t, h, api, fmt, icon, seg } from '../kit.js';
import { groupName, shortName } from './updates-common.js';

/** So viele Rechner zeigt die Liste mit Erklärung; für alle weiteren gibt es die Liste der Rechner. */
const SHOWN = 6;

/**
 * Lädt die betroffenen Rechner und zu jedem, was gescheitert ist.
 * @param {string[]} updateIds
 * @param {{groups?: string[], signal?: AbortSignal}} [o] groups: nur Rechner dieser Gruppen
 * @returns {Promise<{total: number, items: Array<{computer: object, failures: object[]}>}>}
 */
export async function loadFailed(updateIds, o = {}) {
  const list = await api.get('/computers', { query: { 'filter.failed': updateIds.join(','), 'filter.group': o.groups?.length ? o.groups.join(',') : undefined, limit: SHOWN }, signal: o.signal, background: true });
  const items = await Promise.all(list.items.map(async (computer) => {
    const states = await api.get(`/computers/${seg(computer.id)}/updates`, { query: { 'filter.state': 'failed', limit: 100 }, signal: o.signal, background: true });
    return { computer, failures: states.items.filter(s => updateIds.includes(s.id)) };
  }));
  return { total: list.total ?? items.length, items };
}

/**
 * Zeichnet die Rechner, gleiche Ursachen zusammen: „LABOR-PC04 und LABOR-PC12: Auf dem Laufwerk ist nicht genug Platz …“.
 * @param {{total: number, items: object[]}} data
 * @param {{withUpdate?: boolean, allHref?: string}} [o] withUpdate: nennt auch das Update
 */
export function failedList(data, o = {}) {
  const causes = new Map();
  for (const { computer, failures } of data.items) {
    for (const f of failures.length ? failures : [{ error: null }]) {
      const key = (f.error?.code || '') + '|' + (o.withUpdate ? f.id || '' : '');
      if (!causes.has(key)) causes.set(key, { error: f.error, update: f, computers: [] });
      causes.get(key).computers.push({ computer, at: f.at });
    }
  }
  return h('div', { class: 'causes' }, [...causes.values()].map(c => h('article', { class: 'cause' },
    h('p', { class: 'cause-text' }, icon('alert', { size: 17 }), h('span', {}, c.error?.text || t('updates.failed.noReason'), c.error?.code ? h('span', { class: 'code cause-code' }, c.error.code) : null)),
    o.withUpdate && c.update.id ? h('p', { class: 'small muted' }, h('a', { href: '#/updates/' + seg(c.update.id) }, shortName(c.update))) : null,
    h('ul', { class: 'cause-computers' }, c.computers.map(({ computer, at }) => h('li', {}, h('a', { class: 'computer-chip', href: '#/rechner/' + seg(computer.id), title: [groupName(computer.group), at && fmt.dateTimeShort(at)].filter(Boolean).join(' · ') }, icon('monitor', { size: 15 }), computer.name)))))),
  data.total > data.items.length ? h('p', {}, o.allHref ? h('a', { href: o.allHref }, t('updates.failed.all', { count: data.total })) : t('updates.failed.all', { count: data.total })) : null);
}
