// SPDX-License-Identifier: MIT
// Updates: Liste mit Schnellfiltern, Suche und Sammelfreigabe.

import { t, h, api, can, fmt, icon, isAbort, live, dataList, debounce, pageHeader, registerSearch, replace, seg } from '../kit.js';
import { NEW_DAYS, QUICK, SEVERITIES, mergeQuery, quickOf } from './updates-logic.js';
import { decision, need, plainTitle, severity } from './updates-common.js';
import { approve, decline, reset } from './updates-decide.js';
import detail from './updates-detail.js';

/** Auswahl für die Filter Produkt und Art: nur, wozu es Updates gibt. */
const categories = (kind) => async (q, _query, signal) => {
  const list = (await api.get('/catalog/categories', { signal }))[kind === 'product' ? 'products' : 'classifications'];
  const want = q.trim().toLocaleLowerCase();
  return list.filter(c => c.kind === kind && c.updates > 0 && c.name.toLocaleLowerCase().includes(want)).map(c => ({ value: c.id, label: c.name, count: c.updates }));
};

/** Unterzeile einer Zeile: Artikel, Art, Produkt, Datum. */
function about(u) {
  return h('span', { class: 'upd-about' }, [u.kb && 'KB' + u.kb, u.classification?.name, u.products.map(p => p.name).join(', '), u.createdAt && fmt.date(u.createdAt)].filter(Boolean).map(x => h('span', {}, x)));
}

const list = {
  id: 'updates', route: '/updates', nav: { section: 'updates', label: 'ui.nav.updates', icon: 'updates', permission: 'updates.view' },
  render(el, ctx) {
    let quick = quickOf(ctx.query.zeige);
    const pills = h('div', { class: 'pills upd-pills', role: 'group', 'aria-label': t('updates.quick.label') });
    const hint = h('p', { class: 'upd-hint muted', role: 'status' });
    const counts = new Map();

    function drawPills() {
      const focus = pills.contains(document.activeElement) ? /** @type {HTMLElement} */ (document.activeElement).dataset.quick : null;
      replace(pills, QUICK.map(q => h('button', { type: 'button', class: ['pill', q === quick && 'is-on'], 'aria-pressed': String(q === quick), dataset: { quick: q.id }, onclick: () => choose(q) },
        icon(q.icon, { size: 15 }), t('updates.quick.' + q.id), counts.has(q.id) ? h('strong', {}, fmt.compact(counts.get(q.id))) : null)));
      if (focus) /** @type {HTMLElement} */ (pills.querySelector(`[data-quick="${focus}"]`))?.focus({ preventScroll: true });
      hint.textContent = t('updates.quickHint.' + quick.id, { days: NEW_DAYS });
    }
    function choose(q) {
      if (q === quick) return;
      quick = q;
      ctx.setQuery({ ...ctx.query, zeige: q === QUICK[0] ? null : q.id });
      drawPills();
      items.restart();
    }
    async function count() {
      try {
        await Promise.all(QUICK.map(async (q) => { counts.set(q.id, (await api.get('/updates', { query: { ...q.query(), limit: 1 }, signal: ctx.signal, background: true })).total); }));
        drawPills();
      } catch (e) { if (!isAbort(e)) console.warn(e); }
    }

    /** Frisch gelesene Liste und Zahlen, nachdem jemand entschieden hat. */
    const changed = (r) => { if (r) { items.select([]); items.reload(); count(); } return r; };
    const actions = (rows) => [
      can('updates.approve') && rows.some(u => u.deployable && u.approvals?.summary !== 'declined') ? { label: 'updates.approve', icon: 'check', onClick: async () => changed(await approve(rows)) } : null,
      can('updates.decline') && rows.some(u => u.approvals?.summary !== 'declined') ? { label: 'updates.decline', icon: 'block', onClick: async () => changed(await decline(rows)) } : null,
      can(['updates.approve', 'updates.decline']) && rows.some(u => ['approved', 'partlyApproved', 'declined'].includes(u.approvals?.summary)) ? { label: 'updates.reset', icon: 'undo', onClick: async () => changed(await reset(rows)) } : null,
    ];

    const items = dataList({
      id: 'updates', ctx, live: ['catalog', 'approvals'], sort: '-createdAt', label: t('ui.nav.updates'), search: 'updates.search', name: (u) => u.title, href: (u) => '#/updates/' + seg(u.id),
      load: (query, signal) => api.get('/updates', { query: mergeQuery(query, quick.query()), signal }),
      columns: [
        { key: 'title', label: 'updates.column.title', primary: true, sort: true, wrap: true, minWidth: 250, render: (u) => h('span', { class: 'upd-title' }, h('span', {}, plainTitle(u)), about(u)) },
        { key: 'severity', label: 'reports.column.severity', width: 124, sort: 'urgency', sortDesc: true, hideBelow: 620, render: (u) => severity(u.severity), under: (u) => severity(u.severity) },
        { key: 'need', label: 'updates.column.need', width: 176, hideBelow: 760, render: need, under: need },
        { key: 'decision', label: 'updates.column.decision', width: 190, hideBelow: 900, render: decision, under: decision },
        { key: 'size', label: 'updates.column.size', width: 96, sort: true, sortDesc: true, align: 'end', hideBelow: 1100, value: (u) => fmt.bytes(u.size) },
        { key: 'createdAt', label: 'updates.column.created', width: 130, sort: true, sortDesc: true, hidden: true, value: (u) => fmt.date(u.createdAt) },
        { key: 'importedAt', label: 'updates.column.imported', width: 130, sort: true, sortDesc: true, hidden: true, value: (u) => fmt.date(u.importedAt) },
      ],
      filters: [
        { name: 'produkt', field: 'product', type: 'pick', label: 'updates.filter.product', pinned: true, load: categories('product') },
        { name: 'art', field: 'classification', type: 'pick', label: 'updates.filter.kind', pinned: true, load: categories('classification') },
        { name: 'schwere', field: 'severity', type: 'multi', label: 'reports.column.severity', options: [...SEVERITIES.map(s => ({ value: s, label: 'reports.severity.' + s })), { value: 'null', label: 'updates.severityNone' }] },
        { name: 'zustand', field: 'computerState', type: 'multi', label: 'updates.filter.state', options: ['needed', 'downloaded', 'installedPendingRestart', 'installed', 'failed'].map(s => ({ value: s, label: 'reports.state.' + s })) },
        { name: 'erschienen', field: 'createdAt', type: 'period', label: 'updates.column.created' },
        { name: 'neustart', field: 'reboot', type: 'select', label: 'updates.filter.reboot', options: ['neverReboots', 'canRequestReboot', 'alwaysRequiresReboot'].map(r => ({ value: r, label: 'updates.reboot.' + r })) },
        { name: 'verteilung', field: 'rollout', type: 'pick', label: 'updates.filter.rollout', load: async (q, _query, signal) => (await api.get('/rollouts', { query: { 'filter.name': q ? '~' + q : undefined, limit: 50 }, signal })).items.map(r => ({ value: r.id, label: r.name })) },
      ],
      bulk: [
        { id: 'approve', label: 'updates.approve', icon: 'check', permission: 'updates.approve', run: async (_ids, rows) => { changed(await approve(rows)); } },
        { id: 'decline', label: 'updates.decline', icon: 'block', permission: 'updates.decline', run: async (_ids, rows) => { changed(await decline(rows)); } },
        { id: 'reset', label: 'updates.reset', icon: 'undo', permission: ['updates.approve', 'updates.decline'], run: async (_ids, rows) => { changed(await reset(rows)); } },
      ],
      rowActions: (u) => actions([u]),
      empty: () => (quick === QUICK[0]
        ? { icon: 'updates', title: t('updates.empty.title'), text: t('updates.empty.text'), actions: can('sync.manage') ? [{ label: 'updates.empty.sync', icon: 'refresh', kind: 'primary', onClick: () => ctx.navigate('#/abgleich') }] : [] }
        : { icon: 'success', title: t('updates.emptyQuick.' + quick.id), text: t('updates.emptyQuickText'), actions: [{ label: 'updates.quick.current', onClick: () => choose(QUICK[0]) }] }),
    });
    ctx.onQuery((q) => {
      const next = quickOf(q.zeige);
      if (next !== quick) { quick = next; drawPills(); items.restart(); }
      items.applyQuery(q);
    });
    const later = debounce(count, 800);
    ctx.onDispose(live.on('catalog', later));
    ctx.onDispose(live.on('approvals', later));
    ctx.onDispose(() => later.cancel());
    drawPills();
    count();
    el.append(pageHeader({ title: t('ui.nav.updates'), subtitle: t('updates.intro') }), pills, hint, items);
  },
};

registerSearch({
  id: 'updates', order: 10, label: 'ui.nav.updates', icon: 'updates', permission: 'updates.view',
  search: async (q, signal) => (await api.get('/updates', { query: { q, limit: 6, 'filter.expired': 'false' }, signal })).items.map(u => ({ title: u.title, sub: [u.classification?.name, u.superseded && t('updates.superseded.short')].filter(Boolean).join(' · '), href: '#/updates/' + seg(u.id) })),
});

export default [list, detail];
