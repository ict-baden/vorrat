// SPDX-License-Identifier: MIT
// Nachweis: Gruppe und Zeitraum wählen, Bericht als A4-Blatt zum Drucken und Unterschreiben, Gründe für Offenes von Hand, Dateien.

import { t, h, svg, replace, api, can, fmt, button, dialog, download, emptyState, errorNotice, field, form, icon, isAbort, keepFocus, loading, menu, pageHeader, shownName, toast, getLanguage } from '../kit.js';
import { osName } from './computers-model.js';
import { groupOptions, ring, standingBar, standingDot, standings, upToDate } from './computers-common.js';
import { legend } from './updates-common.js';
import { UNASSIGNED } from './groups-common.js';
import { throwRest } from './security-users.js';
import { RANGES, atEnd, rangeError, rangeName, rangeOf, trendPoints } from './reports-model.js';

/** Alle Gruppen nacheinander, jede auf einem eigenen Blatt. */
const ALL = 'alle';

const day = (iso) => fmt.date(iso + 'T12:00:00');
const kb = (u) => (u.kb ? 'KB' + u.kb : '');
/** Zeitpunkt in der Zeitzone des Servers: Auf einem Nachweis darf die Uhr nicht vom Browser abhängen, der ihn druckt. */
const clock = (zone) => {
  const make = (o) => { const f = new Intl.DateTimeFormat(getLanguage(), { timeZone: zone, ...o }); return (at) => f.format(new Date(at)); };
  return { full: make({ dateStyle: 'medium', timeStyle: 'short' }), date: make({ dateStyle: 'medium' }) };
};
const isoIn = (zone, at) => new Intl.DateTimeFormat('en-CA', { timeZone: zone, year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date(at));
const who = (a) => (a ? a.name : '–');

/** Tabelle des Berichts: schlicht, damit sie auf Papier gut aussieht. cols: [Kopf, Inhalt(Zeile), Klasse] */
function sheet(label, cols, rows, rowClass) {
  return h('div', { class: 'ev-scroll', tabindex: '0', role: 'region', 'aria-label': label }, h('table', { class: 'ev-table' }, h('thead', {}, h('tr', {}, cols.map(c => h('th', { scope: 'col', class: c[2] }, c[0])))),
    h('tbody', {}, rows.map(r => h('tr', { class: rowClass?.(r) }, cols.map(c => h('td', { class: c[2] }, c[1](r))))))));
}

function part(title, text, ...body) {
  return h('section', { class: 'ev-part' }, h('h3', {}, title), text ? h('p', { class: 'muted' }, text) : null, body);
}

/** Verlauf des Anteils aktueller Rechner als kleine Linie. */
function trend(e) {
  const [W, H] = [320, 56];
  const points = trendPoints(e.days, e.from, e.to, W, H);
  if (points.length < 2) return null;
  const line = points.map((p, i) => (i ? 'L' : 'M') + p.x + ' ' + p.y).join('');
  const [first, last] = [points[0], points.at(-1)];
  return h('figure', { class: 'ev-trend' }, svg('svg', { viewBox: `-2 -4 ${W + 8} ${H + 8}`, role: 'img', 'aria-label': t('reports.trendLabel', { first: first.percent, last: last.percent }), preserveAspectRatio: 'none' },
    svg('path', { class: 'ev-grid', d: `M0 0H${W}M0 ${H}H${W}` }), svg('path', { class: 'ev-area', d: `${line}L${last.x} ${H}L${first.x} ${H}Z` }), svg('path', { class: 'ev-line', d: line })),
  h('figcaption', { class: 'muted small' }, h('span', {}, day(first.day) + ' · ' + fmt.percent(first.percent / 100)), h('span', {}, day(last.day) + ' · ' + fmt.percent(last.percent / 100))));
}

/** Grund ändern, warum etwas offen ist. true, wenn gespeichert. */
function editReason(x) {
  const f = form({ values: { text: x.reason?.text }, fields: [{ name: 'text', type: 'textarea', label: 'reports.column.reason', optional: true, maxLength: 1000, rows: 3, help: 'reports.reason.help' }] });
  return dialog({
    title: t('reports.reason.title', { name: x.computer.name }), icon: 'edit', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, x.update ? x.update.title || kb(x.update) : t('reports.reason.computer')), f),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { await api.put('/reports/reasons', { computerId: x.computer.id, updateId: x.update?.id ?? null, text: v.values.text ?? '' }); } catch (e) { return throwRest(f, e); }
      toast(t('ui.common.saved'), 'success');
      return true;
    } }],
  }).closed;
}

/** Der Bericht selbst. */
function report(e, reload) {
  const name = shownName(e.group);
  const edit = can('computers.manage');
  const at = clock(e.timeZone);
  const past = e.to < isoIn(e.timeZone, e.generatedAt);
  // für einen vergangenen Zeitraum zählt, wie es an seinem Ende stand; ohne Aufzeichnung bleibt nur der Stand von heute, und das steht dann da
  const end = past ? atEnd(e) : null;
  const c = end?.counts || e.counts;
  const reason = (x, i) => h('div', { class: 'ev-reason' }, x.reason ? h('span', {}, x.reason.text, h('span', { class: 'muted small' }, ' ', t('reports.reason.by', { name: who(x.reason.by), at: at.date(x.reason.at) }))) : h('span', { class: 'ev-blank' }, t('reports.reason.missing')),
    edit ? button({ icon: 'edit', title: x.reason ? 'reports.reason.edit' : 'reports.reason.add', kind: 'ghost', size: 'small', focus: `reason:${e.group.id}:${i}`, className: 'no-print', onClick: async () => { if (await editReason(x)) reload(); } }) : null);
  const open = e.open.map((x, i) => ({ ...x, i }));
  return h('article', { class: 'ev-paper', 'aria-label': t('reports.title', { group: name }) },
    h('header', { class: 'ev-head' }, h('div', {}, h('p', { class: 'ev-plant' }, e.server), h('h2', {}, t('reports.title', { group: name })), e.description ? h('p', { class: 'muted' }, e.description) : null),
      h('dl', { class: 'ev-meta' }, h('dt', {}, t('ui.period.label')), h('dd', {}, t('ui.period.range', { from: day(e.from), to: day(e.to) })), h('dt', {}, t('reports.createdAt')), h('dd', {}, at.full(e.generatedAt)), h('dt', {}, t('reports.createdBy')), h('dd', {}, e.generatedBy))),
    past && !e.days.length ? h('p', { class: 'ev-gap' }, icon('alert', { size: 18 }), h('span', {}, t('reports.noRecords'))) : null,
    h('section', { class: 'ev-sum' }, ring(c, { size: 112 }), h('div', { class: 'ev-sum-main' }, h('p', { class: 'ev-says' }, !c.computers ? t('reports.noComputers') : end ? t('reports.heroAt', { day: day(end.day), current: upToDate(c), count: c.computers }) : t('computers.hero', { current: upToDate(c), count: c.computers })),
      c.computers ? standingBar(c) : null, legend(standings(c)), h('p', { class: 'muted small' }, t(end ? 'reports.resultsNow' : 'reports.resultsAt', { at: at.full(e.generatedAt) })), !past && e.counts.undecided ? h('p', { class: 'muted small' }, t('reports.undecided', { count: e.counts.undecided })) : null), trend(e)),
    part(t('reports.part.open'), t(e.openTotal ? 'reports.part.openText' : 'reports.part.openNone', { count: e.openTotal }), open.length ? sheet(t('reports.part.open'), [
      [t('reports.column.computer'), x => h('strong', {}, x.computer.name), 'ev-name'],
      [t('reports.column.update'), x => (x.update ? h('span', {}, x.update.title || kb(x.update), x.error ? h('span', { class: 'ev-error' }, x.error.text, ' ', h('span', { class: 'mono' }, x.error.code)) : null) : t('reports.silentRow'))],
      [t('reports.column.state'), x => h('span', {}, x.update ? t('reports.state.' + x.state) : t('reports.standing.silent'), x.since ? h('span', { class: 'muted small ev-since' }, t('reports.since', { at: at.date(x.since) })) : null), 'ev-mid'],
      [t('reports.column.reason'), x => reason(x, x.i), 'ev-why']], open) : null, e.openTotal > e.open.length ? h('p', { class: 'muted small' }, t('reports.openMore', { shown: e.open.length, count: e.openTotal })) : null),
    part(t('reports.part.decisions'), t(e.decisions.length ? 'reports.part.decisionsText' : 'reports.part.decisionsNone'), e.decisions.length ? sheet(t('reports.part.decisions'), [
      [t('reports.column.date'), x => at.full(x.at), 'ev-date'],
      [t('reports.column.update'), x => h('span', {}, x.update.title || kb(x.update), x.comment ? h('span', { class: 'muted small ev-since' }, t('reports.comment', { text: x.comment })) : null)],
      [t('reports.column.decision'), x => h('span', {}, t('reports.action.' + x.action), x.deadline ? h('span', { class: 'muted small ev-since' }, t('reports.deadline', { at: at.date(x.deadline) })) : null), 'ev-mid'],
      [t('reports.column.by'), x => h('span', {}, who(x.actor), x.actor?.kind === 'system' && x.actor.name !== 'Vorrat' ? h('span', { class: 'muted small ev-since' }, t('reports.byRule')) : null, x.rollout ? h('span', { class: 'muted small ev-since' }, t('reports.byRollout', { name: x.rollout.name })) : null), 'ev-mid']], e.decisions) : null),
    part(t('reports.part.updates'), t(e.updates.length ? 'reports.part.updatesText' : 'reports.part.updatesNone'), e.updates.length ? sheet(t('reports.part.updates'), [
      [t('reports.column.update'), x => h('span', {}, x.status.title, x.status.severity ? h('span', { class: 'muted small ev-since' }, t('reports.severityLine', { severity: t('reports.severity.' + x.status.severity) })) : null)],
      [t('reports.column.approvedBy'), x => h('span', {}, who(x.approvedBy), h('span', { class: 'muted small ev-since' }, at.date(x.status.approvedAt))), 'ev-mid'],
      [t('reports.column.installed'), x => fmt.integer(x.status.installed), 'num'], [t('reports.column.open'), x => fmt.integer(x.status.open + x.status.unknown), 'num'], [t('reports.column.failed'), x => (x.status.failed ? h('strong', { class: 'text-critical' }, fmt.integer(x.status.failed)) : '0'), 'num']], e.updates.filter(x => x.status.installed + x.status.open + x.status.unknown + x.status.failed > 0)) : null, e.updates.some(x => x.status.open + x.status.unknown > 0) ? h('p', { class: 'muted small' }, t('reports.part.updatesRule')) : null),
    part(t('reports.part.computers'), null, e.computers.length ? sheet(t('reports.part.computers'), [
      [t('reports.column.computer'), x => h('strong', {}, x.name), 'ev-name'], [t('reports.column.windows'), x => h('span', {}, osName(x.os), x.windowsVersion ? h('span', { class: 'muted small ev-since' }, x.windowsVersion) : null)],
      [t('reports.column.standing'), x => standingDot(x.standing), 'ev-mid'], [t('reports.column.installedInPeriod'), x => fmt.integer(x.installedInPeriod), 'num'], [t('reports.column.lastReportAt'), x => (x.lastReportAt ? at.date(x.lastReportAt) : t('computers.never')), 'ev-date']], e.computers) : h('p', { class: 'muted' }, t('reports.noComputersText'))),
    h('section', { class: 'ev-sign' }, e.signatures.map(s => h('div', {}, h('span', { class: 'ev-line-sign' }), h('strong', {}, t('reports.signature.' + s)), h('span', { class: 'muted small' }, t('reports.signLine'))))),
    h('footer', { class: 'ev-foot muted small' }, t('reports.foot', { server: e.server, zone: e.timeZone.replaceAll('_', ' ') })));
}

export default {
  id: 'reports', route: '/nachweis', nav: { section: 'reports', label: 'ui.nav.reports', icon: 'report', permission: 'reports.view' },
  async render(el, ctx) {
    const [groups, status] = await Promise.all([can('computers.view') ? api.get('/computer-groups', { signal: ctx.signal }).then(r => r.items) : null, api.get('/reports/status', { signal: ctx.signal })]);
    const choices = (groups || status.groups.map(g => ({ ...g.group, wave: g.wave }))).filter(g => g.id !== UNASSIGNED || groups?.length === 1);
    const start = rangeOf('thisMonth');
    const known = ctx.query.gruppe === ALL ? { id: ALL } : choices.find(g => g.id === ctx.query.gruppe);
    const state = { group: (known || choices.find(g => status.groups.some(x => x.group.id === g.id && x.counts.computers)) || choices[0])?.id, from: ctx.query.von || start.from, to: ctx.query.bis || start.to };
    const filled = choices.filter(g => status.groups.some(x => x.group.id === g.id && x.counts.computers));
    // Im ersten Monat eines Quartals sind „dieser Monat“ und „dieses Quartal“ dieselben Tage; markiert bleibt, was gedrückt wurde
    let range = rangeName(state.from, state.to);
    const paper = h('div', { class: 'ev-stage' });
    const bar = h('div', { class: 'ev-bar no-print' });
    const actions = h('div', { class: 'row' });

    /** Kennungen der gewählten Gruppen; bei „alle“ nur die mit Rechnern. */
    const chosen = () => (state.group === ALL ? filled.map(g => g.id) : [state.group]);
    let ctrl = null;
    async function load(quiet) {
      const bad = rangeError(state.from, state.to);
      if (bad || !state.group) { replace(paper, bad ? errorNotice({ code: '', ...bad }) : null); return; }
      ctrl?.abort();
      const own = ctrl = new AbortController();
      if (!quiet) { paper.classList.add('is-loading'); if (!paper.childElementCount) replace(paper, loading(t('reports.loading'))); }
      try {
        const get = (group) => api.get('/reports/evidence', { query: { group, from: state.from, to: state.to }, signal: AbortSignal.any([ctx.signal, own.signal]), background: quiet });
        const items = [];
        for (const group of chosen()) items.push(await get(group));
        ctx.title(state.group === ALL ? t('ui.nav.reports') : t('reports.title', { group: shownName(items[0].group) }));
        keepFocus(paper, () => replace(paper, items.map(e => report(e, () => load(true)))));
      } catch (e) { if (!isAbort(e)) replace(paper, errorNotice(e, () => load())); } finally { if (ctrl === own) paper.classList.remove('is-loading'); }
    }
    const choose = (patch) => { Object.assign(state, patch); ctx.setQuery({ gruppe: state.group, von: state.from, bis: state.to }); drawBar(); load(); };

    function drawBar() { keepFocus(bar, () => {
      const group = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', 'data-focus': 'group' }, filled.length > 1 ? h('option', { value: ALL }, t('reports.allGroups')) : null, groupOptions(choices).map(g => h('option', { value: g.value }, g.text))));
      group.value = state.group || '';
      group.addEventListener('change', () => choose({ group: group.value }));
      const ranges = h('div', { class: 'pills', role: 'group', 'aria-label': t('ui.period.label') }, RANGES.map(id => h('button', { type: 'button', class: ['pill', range === id && 'is-on'], 'aria-pressed': String(range === id), 'data-focus': 'range:' + id, onclick: () => { range = id; if (id === 'custom') drawBar(); else choose(rangeOf(id)); } }, t('reports.range.' + id))));
      const date = (key, label) => {
        const input = /** @type {HTMLInputElement} */ (h('input', { type: 'date', class: 'input input-date', value: state[key], 'data-focus': key }));
        input.addEventListener('change', () => { if (input.value) choose({ [key]: input.value }); });
        return field(t(label), input);
      };
      replace(bar, h('div', { class: 'ev-choose' }, field(t('reports.column.group'), group), h('div', { class: 'field' }, h('div', { class: 'field-label' }, t('ui.period.label')), ranges), range === 'custom' ? h('div', { class: 'ev-dates' }, date('from', 'ui.period.from'), date('to', 'ui.period.to')) : null));
    }); }

    if (!choices.length || !status.total.computers) {
      el.append(pageHeader({ title: t('ui.nav.reports'), subtitle: t('reports.intro') }), emptyState({ icon: 'report', title: t('reports.empty'), text: t('reports.emptyText'), actions: can('computers.manage') ? [{ label: 'ui.nav.connect', icon: 'link', kind: 'primary', onClick: () => ctx.navigate('#/anbinden') }] : [] }));
      return;
    }
    const save = button({ label: 'reports.save', icon: 'download', attrs: { 'aria-haspopup': 'menu' } });
    save.addEventListener('click', () => menu(save, ['xlsx', 'csv'].map(format => ({ text: t('ui.list.exportAs', { format: format.toUpperCase() }), icon: 'download', hint: t('reports.format.' + format),
      onClick: async () => { const stop = toast(t('ui.list.exporting'), 'info', { duration: 60_000 }); try { for (const group of chosen()) await download('/reports/evidence/export', { query: { group, from: state.from, to: state.to, format, language: ctx.lang() } }); } catch (e) { if (!isAbort(e)) toast(e); } finally { stop(); } } }))));
    replace(actions, save, button({ label: 'reports.print', icon: 'file', kind: 'primary', onClick: () => window.print() }));
    drawBar();
    await load();
    // Kein Nachladen von selbst: Der Bericht ist ein Stand zu einem Zeitpunkt und soll sich beim Lesen und Drucken nicht ändern.
    ctx.onDispose(() => ctrl?.abort());
    el.append(h('div', { class: 'no-print' }, pageHeader({ title: t('ui.nav.reports'), subtitle: t('reports.intro'), actions: [actions] })), bar, paper);
  },
};
