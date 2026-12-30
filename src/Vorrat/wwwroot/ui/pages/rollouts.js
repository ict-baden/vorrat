// SPDX-License-Identifier: MIT
// Verteilung: laufende als Weg, darunter die früheren. Einzelansicht, Assistent, Wellen und Regeln liegen in eigenen Dateien.

import { t, h, api, can, dataList, debounce, emptyState, errorNotice, fmt, icon, isAbort, keepFocus, live, loading, pageHeader, registerCommand, registerSearch, replace, seg, statusDot } from '../kit.js';
import { miniPath, rolloutPath } from './rollouts-path.js';
import { stopText } from './rollouts-stop.js';
import detail from './rollouts-detail.js';
import start from './rollouts-start.js';
import waves from './rollouts-waves.js';

const STATE = { running: 'busy', paused: 'warning', finished: 'good', cancelled: 'off' };

/** Zustand einer Verteilung mit Wort. */
export const rolloutState = (r) => statusDot(r.state === 'paused' && r.pausedReason !== 'manual' ? 'critical' : STATE[r.state], t('rollouts.stateOf.' + r.state));

const list = {
  id: 'rollouts', route: '/verteilung', nav: { section: 'rollouts', label: 'rollouts.nav.list', icon: 'rollout', order: 10, permission: 'updates.view' },
  render(el, ctx) {
    const now = h('div', { class: 'rollouts-now' }, loading());
    const begin = can('updates.approve') ? [{ label: 'rollouts.start', icon: 'plus', kind: 'primary', focus: 'start', onClick: () => ctx.navigate('#/verteilung/neu') }] : [];
    let shown = '';
    let running = false;

    async function load(quiet = false) {
      try {
        const opts = { signal: ctx.signal, background: quiet };
        const open = (await api.get('/rollouts', { ...opts, query: { 'filter.state': 'running,paused', limit: 20 } })).items;
        const items = await Promise.all(open.map(r => api.get('/rollouts/' + seg(r.id), opts)));
        const seen = JSON.stringify(items);
        if (quiet && seen === shown) return;
        shown = seen;
        keepFocus(now, () => draw(items));
      } catch (e) { if (!isAbort(e) && !quiet) replace(now, errorNotice(e, () => load())); }
    }
    function draw(items) {
      running = items.some(r => r.state === 'running');
      if (!items.length) {
        replace(now, h('section', { class: 'card' }, emptyState({ icon: 'rollout', title: t('rollouts.none.title'), text: t('rollouts.none.text'), actions: begin.map(a => ({ ...a, focus: 'start2' })) })));
        return;
      }
      replace(now, items.map(r => h('section', { class: ['card rollout-card', r.state === 'paused' && 'is-stopped'], 'aria-label': r.name },
        h('header', { class: 'rollout-card-head' }, h('div', {}, h('h2', {}, h('a', { href: '#/verteilung/' + seg(r.id) }, r.name)), h('p', { class: 'muted' }, t('rollouts.about', { count: r.updates, date: fmt.date(r.createdAt), name: r.createdBy?.name || 'Vorrat' }))), rolloutState(r)),
        rolloutPath(r),
        h('footer', { class: 'rollout-card-foot' }, h('p', {}, r.state === 'paused' ? [icon('alert', { size: 17 }), h('span', {}, stopText(r))] : null), h('a', { class: ['btn', r.state === 'paused' && 'btn-primary'], href: '#/verteilung/' + seg(r.id) }, t(r.state === 'paused' ? 'rollouts.decide' : 'rollouts.open'))))));
    }

    const past = dataList({
      id: 'rollouts', ctx, path: '/rollouts', live: 'approvals', sort: '-createdAt', fixedQuery: { 'filter.state': 'finished,cancelled' }, search: 'rollouts.search', label: t('rollouts.past'), href: (r) => '#/verteilung/' + seg(r.id),
      columns: [
        { key: 'name', label: 'rollouts.column.name', primary: true, sort: true, minWidth: 190, wrap: true },
        { key: 'path', label: 'rollouts.column.path', width: 130, hideBelow: 700, render: miniPath },
        { key: 'state', label: 'rollouts.column.state', width: 150, hideBelow: 480, render: rolloutState, under: rolloutState },
        { key: 'updates', label: 'ui.nav.updates', width: 90, align: 'end', hideBelow: 800, value: (r) => fmt.integer(r.updates) },
        { key: 'createdAt', label: 'rollouts.column.started', width: 130, sort: true, sortDesc: true, hideBelow: 600, value: (r) => fmt.date(r.createdAt), under: (r) => fmt.date(r.createdAt) },
        { key: 'finishedAt', label: 'rollouts.column.finished', width: 130, sort: true, sortDesc: true, hideBelow: 900, value: (r) => fmt.date(r.finishedAt) },
      ],
      empty: { line: t('rollouts.pastEmpty') },
    });
    ctx.onQuery(past.applyQuery);
    const later = debounce(() => load(true), 500);
    ctx.onDispose(live.on('approvals', later));
    ctx.onDispose(live.on('computers', later));
    ctx.onDispose(() => later.cancel());
    const tick = setInterval(() => { if (running) { shown = ''; load(true); } }, 60_000);
    ctx.onDispose(() => clearInterval(tick));
    el.append(pageHeader({ title: t('rollouts.nav.list'), subtitle: t('rollouts.intro'), actions: begin }), now, h('h2', { class: 'part-title' }, t('rollouts.past')), past);
    load();
  },
};

registerCommand({ id: 'rollouts.start', order: 10, label: 'rollouts.start', words: 'rollouts.startWords', icon: 'rollout', permission: 'updates.approve', href: '#/verteilung/neu' });
registerSearch({
  id: 'rollouts', order: 20, label: 'ui.nav.rollouts', icon: 'rollout', permission: 'updates.view',
  search: async (q, signal) => (await api.get('/rollouts', { query: { 'filter.name': '~' + q.replace(/([\\,])/g, '\\$1'), limit: 5 }, signal })).items.map(r => ({ title: r.name, sub: t('rollouts.stateOf.' + r.state), href: '#/verteilung/' + seg(r.id) })),
});

export default [list, detail, start, waves];
