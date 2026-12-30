// SPDX-License-Identifier: MIT
// Microsoft-Abgleich: Lage in einem Satz, laufender Abgleich, Zeitplan, Verbindung, Verlauf. Ohne Verbindung: wie Updates sonst hierherkommen.

import { t, h, api, card, confirm, dataList, dialog, errorText, fmt, isAbort, keepFocus, kv, live, pageHeader, progress, registerCommand, replace, seg, statusDot, store, toast, announce, can, debounce } from '../kit.js';
import { demoNote, fact, hero, moment, clock, textButton } from './supply-common.js';
import { linkArt, transferScene } from './supply-art.js';
import { changeMode, editConnection, editSchedule, loadSettings } from './sync-connection.js';
import { contentState, dayStrip, runShare, scheduleTimes, syncState } from './sync-model.js';

const DAYS = 30;

/** Startet einen Abgleich. In der Demo gibt es keinen; das ist kein Fehler, sondern Absicht. */
export async function startSync(scope = 'full') {
  if (store.info?.demo) {
    await dialog({ title: t('sync.demo.title'), icon: 'info', size: 'small', body: h('p', { class: 'dlg-text' }, t('sync.demo.text')) }).closed;
    return null;
  }
  try { return await api.post('/sync/runs', { scope }); } catch (e) {
    if (e.key === 'sync.running') return null; // jemand war schneller; die Seite zeigt den Lauf
    toast(e);
    return null;
  }
}

/** Ergebnis eines Laufs als kurzer Satz. */
export function runResult(run) {
  if (run.state === 'failed') return run.error ? t(run.error.key, run.error.args) : t('sync.result.failed');
  if (run.state !== 'succeeded') return t('sync.result.' + run.state);
  return run.scope === 'categories' ? t('sync.result.categories') : t('sync.result.new', { count: run.newUpdates });
}

const RUN_TONE = { running: 'busy', succeeded: 'good', failed: 'critical', cancelled: 'off' };

function showRun(run) {
  dialog({
    title: t('sync.run.title', { when: moment(run.startedAt) }), icon: 'refresh',
    body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, run.error ? errorText(run.error) : runResult(run)), run.error ? h('p', { class: 'dlg-text' }, t('sync.failed.nothingLost')) : null,
      kv([
        [t('sync.run.trigger'), run.trigger === 'manual' && run.requestedBy ? t('sync.trigger.by', { name: run.requestedBy.name }) : t('sync.trigger.' + run.trigger)], [t('sync.run.scope'), t('sync.scope.' + run.scope)],
        run.finishedAt ? [t('sync.run.duration'), fmt.duration(Date.parse(run.finishedAt) - Date.parse(run.startedAt))] : null, [t('sync.run.read'), t('sync.run.readValue', { count: run.done, size: fmt.bytes(run.receivedBytes) })],
        run.rejected ? [t('sync.run.rejected'), t('sync.run.rejectedValue', { count: run.rejected })] : null], { skipEmpty: true }),
      run.detail ? h('details', { class: 'more' }, h('summary', {}, t('sync.run.detail')), h('pre', { class: 'code-block' }, run.detail)) : null),
  });
}

/** Die letzten Tage als Balken; zeigt auf einen Blick, ob der Abgleich verlässlich läuft. */
function dayBars(runs) {
  const strip = dayStrip(runs, DAYS);
  const most = Math.max(1, ...strip.map(d => d.count));
  const bad = strip.filter(d => d.state === 'failed').length;
  const say = (d) => fmt.date(d.date) + ': ' + (d.state === 'none' ? t('sync.days.none') : d.state === 'failed' ? t('sync.days.failed') : t('sync.result.new', { count: d.count }));
  const summary = t(bad ? 'sync.days.someFailed' : 'sync.days.allGood', { days: DAYS, count: bad });
  const tip = h('p', { class: 'sup-days-tip', 'aria-hidden': 'true' }, summary);
  const bars = h('div', { class: 'sup-days-bars', role: 'img', 'aria-label': summary, onmouseleave: () => { tip.textContent = summary; } }, strip.map((d) => {
    const bar = h('i');
    if (d.state === 'ok' && d.count) bar.style.height = Math.round(16 + 80 * d.count / most) + '%';
    return h('div', { class: ['sup-day', d.state === 'none' && 'is-none', d.state === 'failed' && 'is-failed', d.state === 'ok' && !d.count && 'is-quiet'], onmouseenter: () => { tip.textContent = say(d); } }, d.state === 'failed' ? h('strong', { class: 'sup-day-cross' }, '×') : null, bar);
  }));
  return h('div', { class: 'sup-days' }, bars, h('div', { class: 'sup-days-axis' }, h('span', {}, fmt.date(strip[0].date)), h('span', {}, t('sync.days.today'))), tip);
}

/** Alles, was die Seite braucht. */
async function load(signal, background = false) {
  const [status, settings, selection, content] = await Promise.all([
    api.get('/sync', { signal, background }), loadSettings(signal, background), api.get('/sync/selection', { signal, background }), api.get('/content', { signal, background })]);
  return { status, ...settings, selection, content };
}

function scheduleText(plan) {
  if (!plan.enabled) return t('sync.schedule.isOff');
  if (plan.runsPerDay === 24) return t('sync.schedule.hourly');
  const times = scheduleTimes(plan.hour, plan.runsPerDay);
  return times.length > 4 ? t('sync.schedule.manyTimes', { count: times.length }) : t('sync.schedule.daily', { times: fmt.list([...times].sort().map(clock)) });
}

export default {
  id: 'sync.status', route: '/abgleich', nav: { section: 'sync', label: 'sync.nav.status', icon: 'refresh', order: 10, permission: 'sync.manage' },
  async render(el, ctx) {
    let data = await load(ctx.signal);
    const head = h('div');
    const facts = h('div');
    const history = h('div');
    let bar = null;
    let barText = null;
    let list = null;

    const refresh = async () => {
      try { const next = await load(ctx.signal, true); const was = syncState(data.status); data = next; draw(); const is = syncState(data.status); if (was === 'running' && is !== 'running') { announce(headline(is).title); drawHistory(); } } catch (e) { if (!isAbort(e)) console.warn(e); }
    };
    const soon = debounce(refresh, 200);
    const start = async (e) => { const b = e?.currentTarget; if (b) b.setAttribute('aria-disabled', 'true'); await startSync(); if (b) b.removeAttribute('aria-disabled'); await refresh(); };

    /** Satz, Erklärung und Schritte zur Lage. */
    function headline(state) {
      const s = data.status;
      const again = { label: 'sync.now', icon: 'refresh', kind: 'primary', focus: 'start', onClick: start };
      const choose = { label: 'sync.choose', icon: 'select', kind: 'primary', onClick: () => ctx.navigate('#/abgleich/auswahl') };
      const next = s.nextAt ? t('sync.next', { when: moment(s.nextAt) }) : null;
      switch (state) {
        case 'running': return { title: t('sync.running.' + s.current.scope), sub: null, actions: [{ label: 'sync.stop', icon: 'stop', focus: 'stop', onClick: stop }] };
        case 'empty': return { title: t('sync.empty.title'), sub: t('sync.empty.text'), actions: [choose] };
        case 'waiting': return { title: t('sync.waiting.title'), sub: [t('sync.waiting.text'), next].filter(Boolean).join(' '), actions: [again] };
        case 'failed': return { title: t('sync.failed.title'), sub: errorText(s.last.error), more: [t('sync.failed.nothingLost'), next && t('sync.failed.again', { when: moment(s.nextAt) })].filter(Boolean).join(' '), actions: [{ ...again, label: 'ui.common.retry' }, { label: 'sync.connection.check', icon: 'globe', onClick: () => editConnection().then(ok => { if (ok) refresh(); }) }] };
        case 'offline': return { title: t('sync.offline.title'), sub: t('sync.offline.text'), actions: [can(['transfer.import']) ? { label: 'sync.offline.import', icon: 'download', kind: 'primary', onClick: () => ctx.navigate('#/uebergabe/einlesen') } : null] };
        default: {
          const age = Math.floor((Date.now() - Date.parse(s.lastSuccessAt)) / 86_400_000);
          const found = s.last?.state === 'succeeded' && s.last.scope === 'full' ? t('sync.ok.found', { when: moment(s.lastSuccessAt), count: s.last.newUpdates }) : t('sync.ok.last', { when: moment(s.lastSuccessAt) });
          return { title: age >= 3 && !store.info.demo ? t('sync.ok.old', { count: age }) : t('sync.ok.title'), sub: found, actions: [again] };
        }
      }
    }
    async function stop() {
      const run = data.status.current;
      if (!run || !await confirm({ title: t('sync.stop.title'), text: t('sync.stop.text'), confirmLabel: 'sync.stop' })) return;
      try { await api.post('/sync/runs/' + seg(run.id) + '/cancel', {}); } catch (e) { toast(e); }
      await refresh();
    }
    function drawProgress() {
      const run = data.status.current;
      if (!run || !bar) return;
      const share = runShare(run);
      bar.classList.toggle('is-open', share == null);
      const text = share == null ? t('sync.running.preparing') : t('sync.running.count', { done: run.done, total: run.total, size: fmt.bytes(run.receivedBytes) });
      bar.set(share ?? 0, 1, text);
      barText.textContent = text;
    }
    function draw() {
      const state = syncState(data.status);
      const x = headline(state);
      const running = state === 'running';
      bar = running ? progress({ value: 0, max: 1 }) : null;
      barText = running ? h('p', { class: 'answer-text' }) : null;
      keepFocus(head, () => replace(head, hero({ art: linkArt(state), title: x.title, sub: x.sub, actions: x.actions, body: running ? h('div', { class: 'sup-hero-bar stack' }, bar, barText) : [x.more ? h('p', { class: 'answer-text' }, x.more) : null, demoNote('sync.demo.note')] }),
        state === 'offline' ? card({ className: 'offline-way', title: t('sync.offline.way'), body: transferScene({ here: 'plant', you: t('transfer.scene.you'), labels: ['office', 'carrier', 'plant'].map(k => ({ title: t('transfer.scene.' + k), text: t('transfer.scene.' + k + '.text') })) }) }) : null));
      drawProgress();
      keepFocus(facts, () => replace(facts, h('div', { class: 'sup-facts' }, state === 'offline' ? [filesFact(), modeFact()] : [scheduleFact(), selectionFact(), filesFact(), connectionFact()])));
    }

    // ----- Angaben -----
    const edit = (label, fn, focus) => textButton(label, async () => { if (await fn()) { toast(t('ui.common.saved'), 'success'); await refresh(); } }, focus);
    const scheduleFact = () => fact({ icon: 'clock', label: t('sync.schedule.title'), value: scheduleText(data.schedule.value), sub: data.status.nextAt ? t('sync.next', { when: moment(data.status.nextAt) }) : store.info.demo ? t('sync.demo.schedule') : null, foot: edit('sync.schedule.change', editSchedule, 'schedule') });
    function selectionFact() {
      const products = data.selection.products.filter(p => p.selected).length;
      const kinds = data.selection.classifications.filter(c => c.selected).length;
      const fresh = [...data.selection.products, ...data.selection.classifications].some(x => x.selected && !x.synced);
      return fact({ icon: 'select', label: t('sync.selection.title'), value: products || kinds ? t('sync.selection.count', { products, kinds }) : t('sync.selection.none'), sub: fresh ? t('sync.selection.fresh') : null, foot: h('a', { href: '#/abgleich/auswahl' }, t('sync.selection.change')) });
    }
    const filesFact = () => fact({ icon: 'package', label: t('content.title'), value: t('content.short.' + contentState(data.content), { open: data.content.files.queued + data.content.files.loading + data.content.files.failed + data.content.files.missing }), sub: t('content.short.used', { size: fmt.bytes(data.content.space.usedBytes) }), foot: h('a', { href: '#/abgleich/dateien' }, t('content.show')) });
    const connectionFact = () => fact({ icon: 'globe', label: t('sync.connection.title'), value: data.connection.value.proxyUrl ? t('sync.connection.viaProxy') : t('sync.connection.direct'), sub: data.connection.value.proxyUrl || t('sync.connection.onlyMicrosoft'), foot: edit('sync.connection.change', editConnection, 'connection') });
    const modeFact = () => fact({ icon: 'lock', label: t('sync.connection.title'), value: t('sync.mode.offline.now'), sub: t('sync.mode.offline.sub'), foot: textButton('sync.mode.online.link', async () => { if (await changeMode('online')) refresh(); }, 'mode') });

    // ----- Verlauf -----
    const makeList = () => (list = dataList({
      id: 'sync.runs', ctx, path: '/sync/runs', sort: '-startedAt', label: t('sync.history'), search: false, name: r => moment(r.startedAt), onOpen: showRun,
      columns: [
        { key: 'startedAt', label: 'sync.run.when', primary: true, width: 190, render: r => moment(r.startedAt) },
        { key: 'state', label: 'sync.run.result', minWidth: 200, wrap: true, render: r => { const dot = statusDot(RUN_TONE[r.state], runResult(r)); dot.classList.add('status-wrap'); return dot; } },
        { key: 'trigger', label: 'sync.run.trigger', width: 190, hideBelow: 760, render: r => (r.trigger === 'manual' && r.requestedBy ? r.requestedBy.name : t('sync.trigger.' + r.trigger)) },
      ],
      filters: [{ name: 'state', type: 'multi', label: 'sync.run.result', pinned: true, options: ['succeeded', 'failed', 'cancelled'].map(value => ({ value, text: t('sync.state.' + value) })) }, { name: 'startedAt', type: 'period', label: 'sync.run.when', pinned: true }],
      empty: { line: t('sync.history.none') },
    }));
    async function drawHistory() {
      try {
        const since = new Date();
        since.setDate(since.getDate() - DAYS);
        const { items, total } = await api.get('/sync/runs', { query: { limit: 500, 'filter.startedAt': '>=' + since.toISOString() }, signal: ctx.signal, background: true });
        if (!items.length && !total && data.status.last == null) { replace(history); return; }
        const bars = items.length ? dayBars(items) : h('p', { class: 'muted' }, t('sync.history.none'));
        if (list) { list.reload(); history.querySelector('.sup-days-box').replaceChildren(bars); return; }
        // die Liste entsteht erst beim Aufklappen: Meist genügt der Blick auf die letzten Tage
        const all = h('details', { class: 'more-fields', open: Object.keys(ctx.query).length > 0, ontoggle: () => { if (all.open && !list) all.append(makeList()); } }, h('summary', {}, t('sync.history.all')));
        if (all.open) all.append(makeList());
        replace(history, card({ title: t('sync.history'), body: [h('div', { class: 'sup-days-box' }, bars), all] }));
      } catch (e) { if (!isAbort(e)) console.warn(e); }
    }

    ctx.onDispose(live.on('sync', (d) => {
      const run = data.status.current;
      if (d?.run && run?.id === d.run && d.state === 'running' && d.total != null) { data.status.current = { ...run, ...d, id: run.id }; drawProgress(); } else soon();
    }));
    ctx.onDispose(live.on('settings', soon));
    ctx.onDispose(live.onResync(soon));
    ctx.onQuery((q) => list?.applyQuery(q));
    el.append(pageHeader({ title: t('ui.nav.sync'), subtitle: t('sync.intro') }), head, facts, history);
    draw();
    await drawHistory();
  },
};

registerCommand({ id: 'sync.start', order: 40, label: 'sync.now', icon: 'refresh', permission: 'sync.manage', run: async () => { await startSync(); location.hash = '#/abgleich'; } });
