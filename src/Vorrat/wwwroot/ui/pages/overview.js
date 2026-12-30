// SPDX-License-Identifier: MIT
// Übersicht: „Sind meine Rechner aktuell?“ in einem Blick. Oben Ring und Satz, dann was heute zu tun ist und der Stand der Gruppen, darunter Verlauf und
// Wartungsfenster. Solange nichts eingerichtet ist, stehen hier die ersten Schritte. Kacheln anderer Module (registerTile) folgen darunter.

import { t, h, api, can, debounce, emptyState, errorNotice, fmt, icon, isAbort, keepFocus, live, loading, notice, pageHeader, prefs, registerTile, replace, roleChips, seg, stat, store } from '../kit.js';
import { getTiles } from '../registry.js';
import { attention, firstSteps, isFirstRun, nextWindows, verdict } from './overview-logic.js';
import { trendChart } from './overview-trend.js';
import { groupName, legend } from './updates-common.js';
import { ring, standingBar, standings, undecidedNote, upToDate } from './computers-common.js';
import { quickOf } from './updates-logic.js';
import { stopText } from './rollouts-stop.js';
import { UNASSIGNED } from './rollouts-logic.js';

const SEES = ['reports.view', 'computers.view'];

const standingHref = (id, group) => (can('computers.view') ? '#/rechner?' + new URLSearchParams({ ...(group ? { gruppe: group } : {}), ...(id ? { stand: id } : {}) }) : undefined);
const groupHref = (id) => (can('computers.view') ? '#/rechner/gruppen/' + seg(id) : undefined);

// ---------- Antwort ----------

function hero(status) {
  const { total } = status;
  return h('section', { class: 'card hero', 'aria-labelledby': 'hero-title' }, ring(total, { size: 208, sub: t('overview.upToDate') }),
    h('div', { class: 'hero-text' },
      h('h2', { id: 'hero-title' }, t('overview.answer.' + verdict(total), { current: upToDate(total), count: total.computers })),
      h('p', { class: 'answer-text' }, upToDate(total) === total.computers ? t('overview.answerAll') : t('overview.answerRest', { count: total.computers - upToDate(total) })),
      legend(standings(total).map(p => ({ ...p, href: p.id === 'nothing' ? undefined : standingHref(p.id) }))),
      undecidedNote(total),
      h('p', { class: 'small muted' }, t('overview.asOf', { time: fmt.relative(status.generatedAt) }))));
}

// ---------- Heute zu tun ----------

/** Wohin der Knopf einer Aufgabe führt; ohne Ziel nur der Satz. */
function target(a) {
  if (a.id.startsWith('paused.')) return ['#/verteilung/' + seg(a.subject), 'overview.go.decide'];
  if (a.id === 'failed') return [standingHref('failed'), 'overview.go.computers'];
  if (a.id === 'critical') return ['#/updates?zeige=critical&zustand=needed', 'overview.go.updates'];
  if (a.id === 'undecided') return ['#/updates?zeige=undecided&zustand=needed', 'overview.go.updates'];
  if (a.id.startsWith('disk.')) return ['#/abgleich/dateien', 'overview.go.files'];
  if (a.id.startsWith('fetch.')) return [can('sync.manage') ? '#/abgleich' : null, 'overview.go.sync'];
  if (a.id === 'silent') return [standingHref('silent'), 'overview.go.computers'];
  return [can('computers.view') ? '#/rechner?gruppe=' + UNASSIGNED : null, 'overview.go.assign'];
}

function task(a, rollouts) {
  const [href, label] = target(a);
  const args = { ...a.args, ...(a.args.at ? { at: fmt.relative(a.args.at) } : {}), ...(a.args.free != null ? { free: fmt.bytes(a.args.free), open: fmt.bytes(a.args.open) } : {}) };
  let title;
  let text;
  if (a.id.startsWith('paused.')) {
    title = t('overview.task.paused', { name: a.args.name });
    text = stopText(rollouts.find(r => r.id === a.subject));
  } else if (a.id === 'failed') {
    title = t('overview.task.failed', { count: a.args.count });
    text = a.args.names.length ? a.args.more ? t('overview.task.failedMore', { names: a.args.names.join(', '), count: a.args.more }) : fmt.list(a.args.names) : t('overview.task.failedText');
  } else {
    title = t('overview.task.' + a.id, args);
    text = a.id === 'critical' && a.args.rest ? t('overview.task.criticalRest', { count: a.args.rest }) : t(`overview.task.${a.id}.text`, args);
  }
  return h('li', { class: ['task', 'task-' + a.tone] }, h('span', { class: 'task-icon', 'aria-hidden': 'true' }, icon(a.icon, { size: 20 })), h('div', { class: 'task-text' }, h('h3', {}, title), h('p', {}, text)),
    href ? h('a', { class: ['btn', a.id.startsWith('paused.') && 'btn-primary'], href, 'data-focus': 'task:' + a.id }, t(label)) : null);
}

/** Ruhige Zeile darunter: letzter Abgleich und Platz, auch wenn alles in Ordnung ist. */
function supply(sync, content) {
  const rows = [];
  if (sync) {
    const text = sync.current ? t('overview.sync.running') : sync.mode === 'offline' ? t('overview.sync.offline') : sync.lastSuccessAt ? t('overview.sync.last', { time: fmt.relative(sync.lastSuccessAt), count: sync.last?.newUpdates ?? 0 }) : t('overview.sync.never');
    rows.push(h('a', { class: 'supply-row', href: sync.mode === 'offline' ? '#/uebergabe' : '#/abgleich' }, icon('refresh', { size: 17 }), h('span', {}, text)));
  }
  if (content) {
    const { usedBytes, freeBytes } = content.space;
    rows.push(h('a', { class: 'supply-row', href: '#/abgleich/dateien' }, icon('package', { size: 17 }), h('span', {}, t('overview.disk', { used: fmt.bytes(usedBytes), free: fmt.bytes(freeBytes) })),
      h('span', { class: 'supply-disk', 'aria-hidden': 'true' }, h('i', { style: { width: (100 * usedBytes / Math.max(1, usedBytes + freeBytes)).toFixed(1) + '%' } }))));
  }
  return rows.length ? h('div', { class: 'supply' }, rows) : null;
}

function today(d) {
  const tasks = attention(d);
  return h('section', { class: 'card today', 'aria-labelledby': 'today-title' }, h('h2', { class: 'part-head', id: 'today-title' }, t('overview.today')),
    tasks.length ? h('ul', { class: 'tasks' }, tasks.map(a => task(a, d.paused))) : h('div', { class: 'all-good' }, h('span', { class: 'all-good-icon', 'aria-hidden': 'true' }, icon('check', { size: 26 })), h('div', {}, h('h3', {}, t('overview.nothing')), h('p', { class: 'muted' }, t('overview.nothingText')))),
    supply(d.sync, d.content));
}

// ---------- Gruppen ----------

function groups(status) {
  const shown = status.groups.filter(g => g.counts.computers > 0);
  return h('section', { class: 'card group-bars', 'aria-labelledby': 'groups-title' }, h('h2', { class: 'part-head', id: 'groups-title' }, t('overview.groups')),
    h('ul', {}, shown.map(g => {
      const inner = [h('span', { class: 'group-bar-name' }, h('strong', {}, groupName(g.group)), h('span', { class: 'small muted' }, g.approved ? t('overview.ofCount', { current: upToDate(g.counts), count: g.counts.computers }) : t('overview.noneApproved'))),
        standingBar(g.counts, groupName(g.group)), h('span', { class: 'group-bar-percent' }, g.approved ? fmt.percent((g.counts.percent ?? 0) / 100) : '–')];
      const href = groupHref(g.group.id);
      return h('li', {}, href ? h('a', { class: 'group-bar', href }, inner) : h('div', { class: 'group-bar' }, inner));
    })));
}

// ---------- Wartungsfenster ----------

const clock = (v) => new Intl.DateTimeFormat(document.documentElement.lang, { hour: '2-digit', minute: '2-digit' }).format(new Date(v));
const weekday = (v) => new Intl.DateTimeFormat(document.documentElement.lang, { weekday: 'short' }).format(new Date(v));

/** „Abfüllung 1 gesperrt vom … bis …“; ohne Gruppe gilt die Sperrzeit für alle. */
function blackoutTitle(b, groups) {
  const own = groups.find(g => g.group.id === b.groupId);
  const span = { from: fmt.date(b.startsAt), to: fmt.date(new Date(b.endsAt).getTime() - 1) };
  return own ? t('overview.blackoutGroup', { ...span, group: groupName(own.group) }) : t('overview.blackout', span);
}

function windows(m) {
  const { rows, always, blocked } = nextWindows(m);
  const soon = m.blackouts.filter(b => new Date(b.startsAt) > new Date());
  return h('section', { class: 'card windows', 'aria-labelledby': 'windows-title' }, h('h2', { class: 'part-head', id: 'windows-title' }, t('overview.windows')),
    rows.length ? h('ul', { class: 'window-list' }, rows.slice(0, 4).map(r => h('li', { class: r.open && 'is-open' },
      h('span', { class: 'window-day', 'aria-hidden': 'true' }, h('span', {}, weekday(r.start)), h('strong', {}, String(new Date(r.start).getDate()))),
      h('div', {}, h('a', { class: 'window-group', href: groupHref(r.group.id) }, groupName(r.group)), h('p', { class: 'small muted' }, r.open ? t('overview.windowOpen', { end: clock(r.end) }) : t('overview.windowAt', { date: fmt.date(r.start), start: clock(r.start), end: clock(r.end) })))))) : null,
    soon.length ? h('ul', { class: 'window-notes' }, soon.slice(0, 2).map(b => h('li', {}, icon('block', { size: 16 }), h('span', {}, h('strong', {}, blackoutTitle(b, m.groups)), b.reason ? h('span', { class: 'window-reason' }, b.reason) : null)))) : null,
    blocked.length ? h('p', { class: 'small muted' }, t('overview.blocked', { groups: fmt.list(blocked.map(b => groupName(b.group))) })) : null,
    always.length ? h('p', { class: 'small muted' }, t('overview.always', { groups: fmt.list(always.map(groupName)) })) : null);
}

// ---------- Erste Schritte ----------

/** Drei Schritte bis zum ersten Update. Wer die Einrichtung (setup-next.js) unterbrochen hat, setzt zuerst sie fort. */
function start(steps) {
  const open = !!prefs.get('firstSteps') && can('operations.settings');
  const ways = {
    fetch: (s) => (s.offline ? [can(['transfer.import', 'transfer.export']) && '#/uebergabe', 'overview.step.fetch.offlineDo'] : [can('sync.manage') && '#/abgleich/auswahl', 'overview.step.fetch.do']),
    connect: () => [can('computers.manage') && '#/anbinden', 'overview.step.connect.do'], approve: () => [can('updates.view') && '#/updates', 'overview.step.approve.do'],
  };
  return h('section', { class: 'card first', 'aria-labelledby': 'first-title' }, h('h2', { id: 'first-title' }, t('overview.first.title')), h('p', { class: 'answer-text' }, open ? t('setup.tile.title') + ' ' + t('setup.tile.text') : t('overview.first.text')),
    open ? h('div', { class: 'first-go' }, h('a', { class: 'btn btn-primary btn-large', href: '#/erste-schritte' }, icon('arrowRight'), t('setup.tile.go'))) : null,
    h('ol', { class: 'first-steps' }, steps.map((s, i) => {
      const [href, label] = ways[s.id](s);
      return h('li', { class: ['first-step', s.done && 'is-done', s.now && 'is-now'], 'aria-current': s.now ? 'step' : undefined },
        h('span', { class: 'first-n', 'aria-hidden': 'true' }, s.done ? icon('check', { size: 22 }) : String(i + 1)),
        h('h3', {}, t(`overview.step.${s.id}`), s.done ? h('span', { class: 'sr-only' }, ' – ' + t('overview.step.done')) : null),
        h('p', {}, t(`overview.step.${s.id}.${s.offline ? 'offlineText' : 'text'}`)),
        href ? h('a', { class: ['btn', s.now && !open ? 'btn-primary btn-large' : s.done && 'btn-quiet'], href }, t(label)) : h('p', { class: 'small muted' }, t('overview.step.noRight')));
    })));
}

// ---------- Kacheln anderer Module ----------

registerTile({
  id: 'security.numbers', order: 70, size: 'wide', permission: ['users.view', 'users.sessions', 'apiClients.manage'], visible: () => !can(SEES),
  async render(el, ctx) {
    const get = (path, query) => api.get(path, { query: { limit: 1, ...query }, signal: ctx.signal, background: true });
    const [users, locked, sessions, clients] = await Promise.all([
      can('users.view') ? get('/users') : null, can('users.view') ? get('/users', { 'filter.status': 'locked' }) : null,
      can('users.sessions') ? get('/sessions') : null, can('apiClients.manage') ? get('/api-clients') : null]);
    replace(el, h('div', { class: 'stats' },
      users && stat({ label: t('ui.nav.accounts'), value: String(users.total), icon: 'users', href: '#/benutzer', sub: t('ui.overview.accountsSub') }),
      locked && stat({ label: t('ui.overview.locked'), value: String(locked.total), icon: 'lock', href: '#/benutzer?status=locked', tone: locked.total ? 'warning' : undefined, sub: t(locked.total ? 'ui.overview.lockedSub' : 'ui.overview.lockedNone') }),
      sessions && stat({ label: t('ui.overview.sessions'), value: String(sessions.total), icon: 'monitor', href: '#/benutzer/sitzungen', sub: t('ui.overview.sessionsSub') }),
      clients && stat({ label: t('ui.nav.apiClients'), value: String(clients.total), icon: 'key', href: '#/benutzer/api-zugaenge', sub: t('ui.overview.clientsSub') })));
  },
});

registerTile({
  id: 'overview.me', order: 80, size: 'medium', visible: () => !can(SEES),
  render(el) {
    const { me } = store;
    replace(el, h('h2', { class: 'card-title' }, t('ui.overview.account')), h('p', { class: 'muted' }, t('ui.overview.signedInAs', { name: me.displayName })),
      me.roles.length ? roleChips(me.roles, 6) : h('p', { class: 'muted' }, t('ui.overview.noRole')), h('div', { class: 'tile-foot' }, h('a', { href: '#/konto' }, t('ui.nav.account'))));
  },
});

function tileGrid(ctx) {
  const tiles = getTiles().filter(x => can(x.permission) && x.visible?.() !== false);
  if (!tiles.length) return null;
  return h('div', { class: 'tiles' }, tiles.map((tile) => {
    const box = h('section', { class: ['card', 'tile', 'tile-' + (tile.size || 'medium')], dataset: { tile: tile.id } }, loading());
    const draw = async () => {
      try { await tile.render(box, ctx); } catch (e) { if (!isAbort(e)) { console.warn(e); replace(box, errorNotice(e, draw)); } }
    };
    draw();
    return box;
  }));
}

export default {
  id: 'overview', route: '/uebersicht', nav: { section: 'overview', label: 'ui.nav.overview', icon: 'home' },
  render(el, ctx) {
    const main = h('div', { class: 'overview' });
    const extra = h('div', { class: 'overview-extra' });
    el.append(pageHeader({ title: t('ui.nav.overview'), subtitle: t('ui.overview.hello', { name: store.me.displayName }) }), main, extra);
    const more = tileGrid(ctx);
    if (more) extra.append(more);
    if (!can(SEES)) {
      if (!store.me.roles.length) main.append(notice('warning', t('ui.overview.noRole')));
      else if (!more) main.append(emptyState({ icon: 'home', title: t('ui.table.empty') }));
      return;
    }

    let shown = '';
    async function load(quiet = false) {
      if (!quiet) replace(main, loading());
      const opts = { signal: ctx.signal, background: true };
      const get = (path, query) => api.get(path, { ...opts, query });
      /** Fehlt ein Nebenteil, steht der Rest trotzdem da. */
      const maybe = (right, call) => (can(right) ? call().catch(e => { if (isAbort(e)) throw e; console.warn(e); return null; }) : null);
      try {
        const [status, sync, content, trend, plan, paused, critical, failed, catalog] = await Promise.all([
          get('/reports/status'), maybe('sync.manage', () => get('/sync')), maybe(['updates.view', 'sync.manage'], () => get('/content')), maybe(SEES, () => get('/reports/trend', { days: 90 })),
          maybe('computers.view', () => get('/maintenance', { to: new Date(Date.now() + 14 * 86_400_000).toISOString() })),
          maybe('updates.view', async () => Promise.all((await get('/rollouts', { 'filter.state': 'paused', limit: 5 })).items.map(r => get('/rollouts/' + seg(r.id))))),
          maybe('updates.view', async () => (await get('/updates', { ...quickOf('critical').query(), 'filter.decision': 'undecided', 'filter.computerState': 'needed', limit: 1 })).total),
          maybe('reports.view', async () => (await get('/reports/computers', { standing: 'failed' })).items),
          maybe(['updates.view', 'sync.manage'], () => get('/catalog')),
        ]);
        const seen = JSON.stringify([{ ...status, generatedAt: 0 }, sync, content, trend, plan, paused, critical, failed]);
        if (quiet && seen === shown) return;
        shown = seen;
        // am Anfang zählt nur der nächste Schritt
        extra.hidden = isFirstRun(status);
        const d = { status, sync, content, paused: paused || [], critical, failed: failed || [] };
        keepFocus(main, () => replace(main, isFirstRun(status) ? start(firstSteps({ status, sync, updates: catalog?.updates ?? null })) : [
          hero(status),
          h('div', { class: 'overview-row' }, today(d), groups(status)),
          h('div', { class: ['overview-row', 'is-wide-left'] },
            trend?.items.length > 1 ? h('section', { class: 'card trend-card', 'aria-labelledby': 'trend-title' }, h('h2', { class: 'part-head', id: 'trend-title' }, t('overview.trend')), h('p', { class: 'muted' }, t('overview.trend.text')), trendChart(trend.items, ctx)) : null,
            plan ? windows(plan) : null)]));
      } catch (e) { if (!isAbort(e) && !quiet) replace(main, errorNotice(e, () => load())); }
    }
    const later = debounce(() => load(true), 1500);
    for (const topic of ['computers', 'approvals', 'sync', 'content', 'catalog']) ctx.onDispose(live.on(topic, later));
    ctx.onDispose(() => later.cancel());
    const tick = setInterval(() => load(true), 5 * 60_000);
    ctx.onDispose(() => clearInterval(tick));
    load();
  },
};
