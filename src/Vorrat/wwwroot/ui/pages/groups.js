// SPDX-License-Identifier: MIT
// Rechnergruppen als Karten: wie aktuell, wann das nächste Wartungsfenster beginnt, dazu die Sperrzeiten.

import { t, h, replace, api, seg, can, live, chip, icon, debounce, emptyState, keepFocus, notice, pageHeader, shownName, isAbort, registerSearch } from '../kit.js';
import { STANDINGS } from './computers-model.js';
import { dayTime, ring, toneOf, waveChip } from './computers-common.js';
import { UNASSIGNED, blackoutsCard, editGroup } from './groups-common.js';
import { miniWeek } from './groups-week.js';
import { toDraft } from './groups-model.js';
import detail from './groups-detail.js';

const href = (id) => '#/rechner/gruppen/' + seg(id);

registerSearch({
  id: 'computerGroups', order: 22, label: 'groups.nav', icon: 'group', permission: 'computers.view',
  search: async (q, signal) => {
    const want = q.trim().toLocaleLowerCase();
    return (await api.get('/computer-groups', { signal, background: true })).items.filter(g => shownName(g).toLocaleLowerCase().includes(want)).slice(0, 5).map(g => ({ title: shownName(g), sub: t('groups.computers', { count: g.computers }), href: href(g.id) }));
  },
});

/** Wann das nächste Mal installiert wird, in einem Satz. */
export function windowLine(m) {
  if (!m) return t('groups.always');
  if (!m.windows.length) return m.open ? t('groups.always') : t('groups.blockedUntil', { at: dayTime(m.nextAt || m.until) });
  if (m.open) return m.until ? t('groups.openUntil', { at: dayTime(m.until) }) : t('groups.openNow');
  return m.nextAt ? t('groups.nextAt', { at: dayTime(m.nextAt) }) : t('groups.noNext');
}

function groupCard(g, status, m) {
  const counts = status?.counts;
  const problems = STANDINGS.filter(s => s !== 'current' && counts?.[s]).map(s => t('groups.count.' + s, { count: counts[s] }));
  return h('a', { class: ['card', 'grp-card', 'tone-' + toneOf(counts)], href: href(g.id) },
    h('div', { class: 'grp-head' }, h('h2', {}, shownName(g)), waveChip(g.wave)),
    g.description || g.id === UNASSIGNED ? h('p', { class: 'muted small grp-about' }, g.description || t('groups.unassignedAbout')) : null,
    h('div', { class: 'grp-body' }, counts?.computers ? ring(counts, { size: 72 }) : h('span', { class: 'grp-none' }, icon('monitor', { size: 26 })),
      h('div', { class: 'grp-text' }, h('strong', {}, t('groups.computers', { count: g.computers })), h('span', { class: problems.length ? undefined : 'muted' }, g.computers ? problems.join(', ') || t('groups.allGood') : t('groups.empty')),
        g.computers && status && !status.approved ? chip(t('groups.nothingApproved'), { tone: 'warning', title: t('groups.nothingApprovedHelp') }) : null)),
    h('div', { class: 'grp-window' }, miniWeek((m?.windows || []).map(toDraft)), h('span', { class: ['grp-next', m?.windows.length && m.open && 'is-open'] }, windowLine(m))));
}

const list = {
  id: 'groups', route: '/rechner/gruppen', nav: { section: 'computers', label: 'groups.nav', icon: 'group', order: 20, permission: 'computers.view' },
  async render(el, ctx) {
    const manage = can('computers.manage');
    const view = h('div', { class: 'stack' });
    const create = async () => { const g = await editGroup(null); if (g) ctx.navigate(href(g.id)); };
    async function load(background) {
      const opts = { signal: ctx.signal, background };
      const [groups, status, plan] = await Promise.all([api.get('/computer-groups', opts), api.get('/reports/status', opts), api.get('/maintenance', opts)]);
      const of = (id) => status.groups.find(x => x.group.id === id);
      const items = groups.items.filter(g => g.id !== UNASSIGNED || g.computers || groups.items.length === 1);
      keepFocus(view, () => replace(view,
        status.total.computers ? null : notice('info', t('groups.first'), manage ? { label: 'ui.nav.connect', icon: 'link', onClick: () => ctx.navigate('#/anbinden') } : null),
        items.length ? h('div', { class: 'grp-grid' }, items.map(g => groupCard(g, of(g.id), plan.groups.find(x => x.group.id === g.id)))) : emptyState({ icon: 'group', title: t('groups.none'), text: t('groups.intro') }),
        blackoutsCard({ blackouts: plan.blackouts, groups: groups.items, onChange: () => load(true) })));
    }
    await load(false);
    const soon = debounce(() => load(true).catch(e => { if (!isAbort(e)) console.warn(e); }), 500);
    ctx.onDispose(live.on('computers', soon));
    ctx.onDispose(live.on('approvals', soon));
    ctx.onDispose(live.onResync(soon));
    ctx.onDispose(() => soon.cancel());
    el.append(pageHeader({ title: t('groups.nav'), subtitle: t('groups.intro'), actions: [manage && { label: 'groups.create', icon: 'plus', kind: 'primary', onClick: create }] }), view);
  },
};

export default [list, detail];
