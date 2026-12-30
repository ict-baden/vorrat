// SPDX-License-Identifier: MIT
// Rechner: wie viele aktuell sind, Liste mit Filtern, Umziehen in eine andere Gruppe.

import { t, h, replace, api, seg, can, live, ago, fmt, chip, dataList, debounce, pageHeader, notice, shownName, isAbort, registerSearch, registerCommand } from '../kit.js';
import { STANDINGS, TONES, osName } from './computers-model.js';
import { deleteComputer, groupOptions, moveComputers, ring, standingBar, standingDot, undecidedNote, upToDate } from './computers-common.js';
import detail from './computers-detail.js';

const ROUTE = '/rechner';
const href = (c) => '#/rechner/' + seg(c.id);

registerSearch({
  id: 'computers', order: 20, label: 'ui.nav.computers', icon: 'monitor', permission: 'computers.view',
  search: async (q, signal) => (await api.get('/computers', { query: { q, limit: 6 }, signal, background: true })).items.map(c => ({ title: c.name, sub: [shownName(c.group), t('reports.standing.' + (c.standing || 'silent'))].join(' · '), href: href(c) })),
});
registerCommand({ id: 'computers.connect', order: 25, label: 'ui.nav.connect', icon: 'link', permission: 'computers.manage', href: '#/anbinden' });

/** Kopf der Liste: Ring, Satz und vier Knöpfe, die nach dem Stand filtern. */
function summary(counts, active, pick) {
  const open = counts.computers - upToDate(counts);
  return h('section', { class: 'card cmp-hero' }, ring(counts, { size: 104 }),
    h('div', { class: 'cmp-hero-main' },
      h('h2', { class: 'answer-title' }, t('computers.hero', { current: upToDate(counts), count: counts.computers })),
      h('p', { class: 'muted' }, t(open ? 'computers.heroOpen' : 'computers.heroGood', { count: open })), undecidedNote(counts),
      standingBar(counts),
      h('div', { class: 'pills', role: 'group', 'aria-label': t('computers.filter.standing') }, STANDINGS.map(s => h('button', {
        type: 'button', class: ['pill', active === s && 'is-on'], 'aria-pressed': String(active === s), dataset: { focus: 'standing:' + s }, onclick: () => pick(active === s ? null : s),
      }, h('span', { class: 'dot dot-' + TONES[s], 'aria-hidden': 'true' }), t('reports.standing.' + s), h('strong', {}, fmt.integer(counts[s])))))));
}

const list = {
  id: 'computers', route: ROUTE, nav: { section: 'computers', label: 'computers.nav', icon: 'monitor', order: 10, permission: 'computers.view' },
  async render(el, ctx) {
    const manage = can('computers.manage');
    let groups = (await api.get('/computer-groups', { signal: ctx.signal })).items;
    const hero = h('div', { class: 'cmp-top' });
    const twins = h('div');

    /** Zahlen über der Liste; ist nach genau einer Gruppe gefiltert, gelten sie für diese. */
    async function count() {
      try {
        const [status, double] = await Promise.all([api.get('/reports/status', { signal: ctx.signal, background: true }), api.get('/computers', { query: { 'filter.duplicate': 'true', limit: 1 }, signal: ctx.signal, background: true })]);
        const chosen = ctx.query.gruppe && !ctx.query.gruppe.includes(',') ? ctx.query.gruppe : null;
        const counts = chosen ? status.groups.find(g => g.group.id === chosen)?.counts : status.total;
        const focus = hero.contains(document.activeElement) ? /** @type {HTMLElement} */ (document.activeElement).dataset.focus : null;
        replace(hero, counts?.computers ? summary(counts, ctx.query.stand || null, (stand) => filter({ stand })) : null);
        if (focus) /** @type {HTMLElement} */ (hero.querySelector(`[data-focus="${focus}"]`))?.focus({ preventScroll: true });
        replace(twins, double.total && !ctx.query.doppelt ? notice('warning', t('computers.twins', { count: double.total }), { label: 'computers.twinsShow', onClick: () => filter({ doppelt: 'true', stand: null }) }) : null);
      } catch (e) { if (!isAbort(e)) console.warn(e); }
    }
    const soon = debounce(count, 300);
    function filter(patch) {
      const query = Object.fromEntries(Object.entries({ ...ctx.query, ...patch }).filter(([, v]) => v));
      ctx.setQuery(query);
      items.applyQuery(query);
      count();
    }
    const move = async (rows) => { if (await moveComputers(rows)) { items.select([]); items.reload(); count(); } };

    const items = dataList({
      id: 'computers', ctx, live: 'computers', sort: 'name', label: t('ui.nav.computers'), search: 'computers.search', href,
      load: (query, signal) => { soon(); return api.get('/computers', { query, signal }); },
      columns: [
        { key: 'name', label: 'computers.column.name', primary: true, sort: true, minWidth: 190, render: (c) => h('span', { class: 'cmp-name' }, h('span', {}, c.name), h('span', { class: 'cell-under' }, osName(c.os) || t('computers.osUnknown'))) },
        { key: 'standing', label: 'computers.column.standing', width: 210, hideBelow: 480, render: standing, under: standing },
        { key: 'group', label: 'computers.column.group', width: 170, sort: 'groupPosition', hideBelow: 760, render: (c) => shownName(c.group), under: (c) => shownName(c.group) },
        { key: 'lastSeenAt', label: 'computers.column.contact', width: 150, sort: true, sortDesc: true, hideBelow: 640, render: (c) => ago(c.lastSeenAt), under: (c) => ago(c.lastSeenAt) },
        { key: 'note', label: 'computers.column.note', width: 200, hideBelow: 1250 },
        { key: 'address', label: 'computers.column.address', width: 140, sort: true, hidden: true, mono: true },
        { key: 'windowsVersion', label: 'reports.column.windowsVersion', width: 150, sort: true, hidden: true, mono: true },
      ],
      filters: [
        { name: 'gruppe', field: 'group', type: 'multi', label: 'computers.column.group', pinned: true, options: () => groupOptions(groups).map(({ value, text }) => ({ value, text })) },
        { name: 'stand', type: 'multi', label: 'computers.filter.standing', pinned: true, options: STANDINGS.map(s => ({ value: s, label: 'reports.standing.' + s })), toApi: (v) => ({ standing: v.split(',') }) },
        { name: 'kontakt', type: 'select', label: 'computers.filter.contact', pinned: true, options: [1, 7, 30].map(d => ({ value: String(d), text: t('computers.filter.notSince', { count: d }) })), toApi: (v) => ({ 'filter.lastSeenAt': '<' + new Date(Date.now() - Number(v) * 86_400_000).toISOString() }) },
        { name: 'zustand', field: 'state', type: 'multi', label: 'computers.filter.state', options: ['needed', 'installedPendingRestart', 'failed'].map(s => ({ value: s, label: 'reports.state.' + s })) },
        { name: 'windows', field: 'os', type: 'text', label: 'computers.filter.os' },
        { name: 'suche', field: 'searchFailed', type: 'select', label: 'computers.filter.search', options: [{ value: 'true', label: 'computers.filter.searchFailed' }] },
        { name: 'doppelt', field: 'duplicate', type: 'select', label: 'computers.filter.duplicate', options: [{ value: 'true', label: 'computers.filter.duplicateYes' }] },
      ],
      bulk: manage ? [
        { id: 'move', label: 'computers.move', icon: 'group', run: async (_ids, rows) => { await move(rows); } },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, done: 'ui.list.bulkDeleted', confirm: (rows) => ({ title: t('computers.delete.many', { count: rows.length }), text: t('computers.delete.text'), confirmLabel: 'ui.common.delete' }), run: (ids) => api.post('/computers/bulk', { action: 'delete', ids }) },
      ] : [],
      rowActions: manage ? (c) => [{ label: 'computers.move', icon: 'group', onClick: () => move([c]) }, { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: async () => { if (await deleteComputer(c)) items.reload(); } }] : undefined,
      views: [{ id: 'attention', label: 'computers.view.attention', query: { stand: 'failed,behind' } }, { id: 'silent', label: 'computers.view.silent', query: { stand: 'silent' } }, { id: 'restart', label: 'computers.view.restart', query: { zustand: 'installedPendingRestart' } }],
      empty: { icon: 'monitor', title: t('computers.empty'), text: t('computers.emptyText'), actions: manage ? [{ label: 'ui.nav.connect', icon: 'link', kind: 'primary', onClick: () => ctx.navigate('#/anbinden') }] : [] },
    });
    ctx.onDispose(() => soon.cancel());
    ctx.onDispose(live.on('computers', async (d) => { if (d?.group) try { groups = (await api.get('/computer-groups', { signal: ctx.signal, background: true })).items; } catch (e) { if (!isAbort(e)) console.warn(e); } }));
    ctx.onDispose(live.on('approvals', soon));
    ctx.onQuery((q) => { items.applyQuery(q); count(); });
    el.append(pageHeader({ title: t('ui.nav.computers'), subtitle: t('computers.intro'), actions: [manage && { label: 'ui.nav.connect', icon: 'link', onClick: () => ctx.navigate('#/anbinden') }] }), hero, twins, items);
  },
};

/** Stand mit dem, was zusätzlich auffällt. */
function standing(c) {
  return h('span', { class: 'cmp-standing' }, standingDot(c.standing),
    c.updates.installedPendingRestart ? chip(t('computers.chip.restart'), { icon: 'refresh' }) : null, c.duplicate ? chip(t('computers.chip.duplicate'), { tone: 'warning', icon: 'copy' }) : null);
}

export default [list, detail].flat();
