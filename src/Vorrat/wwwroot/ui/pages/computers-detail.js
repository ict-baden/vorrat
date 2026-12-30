// SPDX-License-Identifier: MIT
// Ein Rechner: wie es um ihn steht, was offen oder gescheitert ist und was hilft, Verlauf, Angaben.

import { t, h, replace, api, seg, can, live, ago, fmt, icon, chip, card, kv, tabs, form, dialog, button, breadcrumb, pageHeader, notice, emptyState, errorNotice, debounce, keepFocus, loading, shownName, isAbort } from '../kit.js';
import { STANDING_ICONS, TONES, foldEvents, osName, sortUpdates } from './computers-model.js';
import { dayTime, deleteComputer, moveComputers } from './computers-common.js';
import { throwRest } from './security-users.js';

const EVENTS = 200;
/** Farbe eines Vorgangs im Verlauf. */
const EVENT_TONES = { installed: 'good', restarted: 'good', installedPendingRestart: 'warning', installCanceled: 'warning', removed: 'off', reverted: 'warning', hidden: 'warning' };
const eventTone = (type) => (type.endsWith('Failed') ? 'critical' : EVENT_TONES[type] || 'unknown');

/** Titel eines Updates als Verweis, wenn man Updates sehen darf. */
function updateLink(u) {
  const text = u.title || (u.kb ? 'KB' + u.kb : t('computers.updateGone'));
  return can('updates.view') && u.title ? h('a', { href: '#/updates/' + seg(u.id) }, text) : h('span', {}, text);
}

/** Zeile eines Updates mit einem Satz darunter. */
function updateRow(u, line, extra) {
  return h('li', { class: 'upd-row' }, h('div', { class: 'upd-row-main' }, updateLink(u), line ? h('p', { class: 'muted small' }, line) : null, extra),
    u.severity ? chip(t('reports.severity.' + u.severity), { tone: u.severity === 'critical' ? 'critical' : u.severity === 'important' ? 'warning' : undefined }) : null);
}

function section(iconName, tone, title, text, rows) {
  return rows.length ? h('section', { class: ['card', 'cmp-section', 'tone-' + tone] },
    h('h2', { class: 'cmp-section-title' }, icon(iconName, { size: 18 }), title), text ? h('p', { class: 'muted' }, text) : null, h('ul', { class: 'upd-rows' }, rows)) : null;
}

/** Großer Satz oben: wie es steht und was als Nächstes geschieht. */
function verdict(c, sorted, plan) {
  let text;
  if (c.standing === 'silent') text = t(c.lastReportAt ? 'computers.verdict.silentText' : 'computers.verdict.neverText', { ago: fmt.relative(c.lastSeenAt) });
  else if (c.standing === 'failed') text = t('computers.verdict.failedText');
  else if (c.standing === 'behind') {
    text = sorted.restart.length && !sorted.coming.length ? t('computers.verdict.restartText')
      : plan && !plan.windowOpen && plan.nextWindowAt ? t('computers.verdict.windowText', { at: dayTime(plan.nextWindowAt) }) : t('computers.verdict.behindText');
  } else if (sorted.coming.length) text = t('computers.verdict.currentLater', { count: sorted.coming.length });
  else text = t(sorted.undecided.length ? 'computers.verdict.currentUndecided' : 'computers.verdict.currentText', { count: sorted.undecided.length });
  const steps = c.standing === 'silent' ? h('ol', { class: 'do-steps' }, ['power', 'network', 'settings', 'gone'].map(k => h('li', {}, t('computers.silentStep.' + k)))) : null;
  return h('section', { class: ['card', 'verdict', 'tone-' + TONES[c.standing || 'silent']] },
    h('span', { class: 'verdict-icon' }, icon(STANDING_ICONS[c.standing || 'silent'], { size: 30 })),
    h('div', { class: 'verdict-main' }, h('h2', { class: 'answer-title' }, t('computers.verdict.' + (c.standing || 'silent'), { count: Math.max(1, sorted.failed.length) })), h('p', { class: 'answer-text' }, text), steps));
}

function openPanel(c, sorted, reasons) {
  const lineOf = (u) => (reasons?.has(u.id) ? t('approvals.reason.' + reasons.get(u.id).reason) : t('reports.state.' + u.state));
  const parts = [
    section('error', 'critical', t('computers.section.failed'), null, sorted.failed.map(u => updateRow(u, t('computers.failedAt', { ago: fmt.relative(u.at) }),
      u.error ? h('div', { class: 'explain' }, h('p', {}, u.error.text), h('p', { class: 'muted small' }, t('computers.errorCode', { code: u.error.code }))) : null))),
    section('refresh', 'warning', t('computers.section.restart'), t('computers.section.restartText'), sorted.restart.map(u => updateRow(u, null))),
    section('clock', 'warning', t('computers.section.coming'), null, sorted.coming.map(u => updateRow(u, lineOf(u)))),
    section('help', 'off', t('computers.section.undecided'), t('computers.section.undecidedText'), sorted.undecided.map(u => updateRow(u, null))),
  ].filter(Boolean);
  if (parts.length) return parts;
  return c.lastReportAt ? emptyState({ icon: 'success', title: t('computers.nothingOpen'), text: t('computers.nothingOpenText') }) : emptyState({ icon: 'clock', title: t('computers.noReport'), text: t('computers.noReportText') });
}

function installedPanel(items) {
  return items.length ? h('section', { class: 'card' }, h('ul', { class: 'upd-rows' }, items.map(u => updateRow(u, t('computers.installedAt', { at: fmt.date(u.at) }))))) : emptyState({ icon: 'updates', title: t('computers.nothingInstalled') });
}

function history(events, more) {
  if (!events.length) return emptyState({ icon: 'history', title: t('computers.noHistory'), text: t('computers.noHistoryText') });
  return h('section', { class: 'card' }, h('ul', { class: 'timeline' }, foldEvents(events).map(e => h('li', {}, h('span', { class: 'dot dot-' + eventTone(e.type), 'aria-hidden': 'true' }),
    h('div', {}, h('strong', {}, t('computers.event.' + e.type)), e.times > 1 ? h('span', { class: 'muted' }, ' ', t('computers.times', { count: e.times })) : null,
      e.update ? h('p', {}, updateLink(e.update)) : null, e.error ? h('p', { class: 'muted' }, e.error.text, ' ', h('span', { class: 'mono' }, e.error.code)) : null),
    h('span', { class: 'timeline-when muted small', title: fmt.dateTime(e.at) }, fmt.dateTimeShort(e.at))))),
  more ? h('p', { class: 'muted small' }, t('computers.historyMore', { count: EVENTS })) : null);
}

/** Notiz ändern; liefert den neuen Stand oder null. */
function editNote(c) {
  const f = form({ values: { note: c.note }, fields: [{ name: 'note', type: 'textarea', label: 'computers.column.note', optional: true, maxLength: 2000, rows: 4, help: 'computers.noteHelp' }] });
  return dialog({
    title: t('computers.noteTitle', { name: c.name }), icon: 'note', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await api.put('/computers/' + seg(c.id), v.values, { version: c.version }); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
}

export default {
  id: 'computers.detail', parent: 'computers', route: '/rechner/:id', permission: 'computers.view',
  async render(el, ctx) {
    const url = '/computers/' + seg(ctx.params.id);
    const manage = can('computers.manage');
    const view = h('div', { class: 'stack cmp-detail' });
    let c, updates, plan, tab = ['offen', 'installiert', 'verlauf'].includes(ctx.query.zeige) ? ctx.query.zeige : 'offen';

    async function load(background) {
      const opts = { signal: ctx.signal, background };
      [c, updates] = await Promise.all([api.get(url, opts), api.all(url + '/updates', opts)]);
      plan = can('updates.view') ? await api.get('/approvals/groups/' + seg(c.group.id), opts) : null;
      ctx.title(c.name);
      keepFocus(view, draw);
    }
    const again = () => load(true).catch(e => { if (!isAbort(e)) { if (e.status === 404) ctx.missing(); else console.warn(e); } });

    function facts() {
      const d = c.duplicate;
      return h('div', { class: 'aside-cards' },
        d ? h('section', { class: 'card cmp-twin' }, h('h2', { class: 'cmp-section-title' }, icon('copy', { size: 18 }), t('computers.twin.title')),
          h('div', { class: 'twin-names' }, h('span', {}, c.name), icon('swap', { size: 16 }), h('span', {}, d.otherName)), h('p', {}, t('computers.twin.text', { name: c.name, other: d.otherName, ago: fmt.relative(d.at) })), h('p', { class: 'explain' }, t(d.adviceKey))) : null,
        card({ title: t('computers.facts'), body: kv([
          [t('computers.column.group'), h('span', { class: 'row' }, h('a', { href: '#/rechner/gruppen/' + seg(c.group.id) }, shownName(c.group)), manage ? button({ label: 'computers.change', size: 'small', kind: 'quiet', focus: 'move', onClick: async () => { if (await moveComputers([c])) again(); } }) : null)],
          c.requestedGroup ? [t('computers.fact.requested'), c.requestedGroup] : null,
          [t('computers.column.contact'), ago(c.lastSeenAt)], [t('reports.column.lastReportAt'), ago(c.lastReportAt, t('computers.never'))], [t('computers.fact.first'), fmt.date(c.firstSeenAt)],
          [t('computers.fact.windows'), osName(c.os)], [t('reports.column.windowsVersion'), c.windowsVersion, { mono: true }], [t('computers.column.address'), c.address, { mono: true }],
          [t('computers.fact.model'), [c.manufacturer, c.model].filter(Boolean).join(' ')], [t('computers.fact.restarted'), c.restartedAt ? ago(c.restartedAt) : null],
        ], { skipEmpty: true }) }),
        c.note || manage ? card({ title: t('computers.column.note'), actions: manage ? [{ label: c.note ? 'ui.common.edit' : 'computers.noteAdd', kind: 'quiet', focus: 'note', onClick: async () => { if (await editNote(c)) again(); } }] : [], body: h('p', { class: c.note ? 'cmp-note' : 'muted' }, c.note || t('computers.noteNone')) }) : null);
    }

    function draw() {
      const reasons = plan && new Map(plan.items.map(x => [x.id, x]));
      const sorted = sortUpdates(updates, reasons);
      const open = sorted.failed.length + sorted.restart.length + sorted.coming.length + sorted.undecided.length;
      const panel = h('div', { class: 'stack', role: 'tabpanel', id: 'cmp-panel' });
      const show = async () => {
        if (tab === 'offen') replace(panel, openPanel(c, sorted, reasons));
        else if (tab === 'installiert') replace(panel, installedPanel(sorted.installed));
        else {
          replace(panel, loading());
          try { const r = await api.get(url + '/events', { query: { limit: EVENTS }, signal: ctx.signal, background: true }); replace(panel, history(r.items, !!r.next)); } catch (e) { if (!isAbort(e)) replace(panel, errorNotice(e, show)); }
        }
      };
      replace(view,
        breadcrumb([{ text: t('ui.nav.computers'), href: ctx.listHref('/rechner') }, { text: c.name }]),
        pageHeader({ title: c.name, icon: 'monitor', subtitle: h('span', { class: 'row' }, [osName(c.os), shownName(c.group)].filter(Boolean).join(' · ')),
          actions: manage ? [{ label: 'computers.move', icon: 'group', focus: 'move-top', onClick: async () => { if (await moveComputers([c])) again(); } }, { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: async () => { if (await deleteComputer(c)) ctx.navigate(ctx.listHref('/rechner')); } }] : [] }),
        verdict(c, sorted, plan),
        c.searchError ? notice('error', [h('strong', {}, t('computers.searchFailed', { ago: fmt.relative(c.searchErrorAt) })), ' ', c.searchError.text, ' ', h('span', { class: 'mono' }, c.searchError.code)]) : null,
        h('div', { class: 'with-aside aside-wide' },
          h('div', { class: 'cmp-main' }, tabs({ label: c.name, active: tab, panelId: 'cmp-panel', items: [{ id: 'offen', label: 'computers.tab.open', icon: 'clock', badge: open || undefined }, { id: 'installiert', label: 'computers.tab.installed', icon: 'success', badge: sorted.installed.length || undefined }, { id: 'verlauf', label: 'computers.tab.history', icon: 'history' }],
            onChange: (id) => { tab = id; ctx.setQuery({ zeige: id === 'offen' ? null : id }); show(); } }), panel),
          facts()));
      show();
    }

    await load(false);
    const soon = debounce(again, 500);
    ctx.onDispose(live.on('computers', (d) => { if (!d?.computer || d.computer === c.id) soon(); }));
    ctx.onDispose(live.on('approvals', soon));
    ctx.onDispose(live.onResync(soon));
    ctx.onDispose(() => soon.cancel());
    el.append(view);
  },
};
