// SPDX-License-Identifier: MIT
// Update-Dateien: Platz auf dem Datenträger, laufende Downloads, Aufräumen mit Vorschau, alle Dateien.

import { t, h, api, announce, can, card, dataList, debounce, dialog, errorText, fmt, isAbort, keepFocus, live, notice, pageHeader, progress, replace, seg, statusDot, store, table, toast } from '../kit.js';
import { demoNote, hero, moment } from './supply-common.js';
import { contentState, spaceParts } from './sync-model.js';

const FILE_TONE = { missing: 'unknown', queued: 'off', loading: 'busy', ready: 'good', failed: 'critical' };
const manage = () => can('sync.manage');

/** Balken über den ganzen Datenträger mit Legende. */
function spaceGraphic(space) {
  const p = spaceParts(space);
  const parts = /** @type {Array<[string, number]>} */ ([['used', p.used], ['open', p.open], ['usable', p.usable], ['reserved', p.reserved]]).filter(([, bytes]) => bytes > 0);
  const bar = h('div', { class: 'space-bar', role: 'img', 'aria-label': parts.map(([k, bytes]) => t('content.space.' + k) + ': ' + fmt.bytes(bytes)).join(', ') }, parts.map(([k, bytes]) => {
    const i = h('i', { class: 'space-' + k, title: t('content.space.' + k) + ': ' + fmt.bytes(bytes) });
    i.style.flexGrow = String(bytes / p.total);
    i.style.flexBasis = '0';
    return i;
  }));
  return h('div', {}, bar, h('ul', { class: 'space-legend' }, parts.map(([k, bytes]) => h('li', {}, h('span', { class: ['space-key', 'space-' + k], 'aria-hidden': 'true' }), h('strong', {}, fmt.bytes(bytes)), h('span', {}, t('content.space.' + k))))));
}

/** Zeigt, was das Aufräumen löscht, und führt es aus. Liefert das Ergebnis oder null. */
async function cleanup() {
  let all = false;
  const [soft, hard] = await Promise.all([api.get('/content/cleanup'), api.get('/content/cleanup', { query: { all: true } })]);
  const body = h('div', { class: 'stack' });
  const more = hard.files > soft.files;
  const now = () => (all ? hard : soft);
  if (!soft.files) all = true;
  function draw() {
    const x = now();
    keepFocus(body, () => replace(body, h('p', { class: 'dlg-text' }, t('content.cleanup.what', { count: x.files, size: fmt.bytes(x.bytes) })),
      more && soft.files ? h('label', { class: 'check-row' }, h('input', { type: 'checkbox', class: 'check', name: 'all', checked: all, onchange: (e) => { all = e.target.checked; draw(); } }), h('span', {}, t('content.cleanup.all', { count: hard.files - soft.files }))) : null,
      table({ label: t('content.cleanup.title'), rows: x.items, key: f => f.sha256, filter: false, maxHeight: '260px', sort: { key: 'size', dir: 'desc' }, columns: [
        { key: 'name', label: 'content.column.name', wrap: true, minWidth: 180 }, { key: 'unusedSince', label: 'content.column.unusedSince', width: 130, render: f => fmt.date(f.unusedSince), hideBelow: 480 }, { key: 'size', label: 'content.column.size', width: 100, align: 'end', render: f => fmt.bytes(f.size) }] }),
      x.files > x.items.length ? h('p', { class: 'muted small' }, t('content.cleanup.largest', { count: x.items.length })) : null));
  }
  draw();
  return await dialog({ title: t('content.cleanup.title'), icon: 'trash', body, actions: [{ label: 'ui.common.cancel', value: null }, { label: 'content.cleanup.do', kind: 'danger', submit: true, onClick: () => api.post('/content/cleanup', { all }) }], initialFocus: 'button' }).closed || null;
}

export default {
  id: 'content.files', route: '/abgleich/dateien', nav: { section: 'sync', label: 'content.title', icon: 'package', order: 30, permission: ['sync.manage', 'updates.view'] },
  async render(el, ctx) {
    const get = (path, query, background = true) => api.get(path, { query, signal: ctx.signal, background });
    const loadAll = async (background) => {
      const [overview, loading, failed] = await Promise.all([get('/content', undefined, background), get('/content/files', { 'filter.state': 'loading', limit: 10 }, background), get('/content/files', { 'filter.state': 'failed', limit: 5 }, background)]);
      return { overview, loading: loading.items, failed: failed.items };
    };
    let data = await loadAll(false);
    const head = h('div');
    const work = h('div', { class: 'gap-top' });
    const tidy = h('div', { class: 'gap-top' });
    /** Laufende Downloads: Kennung → Balken, damit Fortschritt nichts neu zeichnet. */
    const bars = new Map();

    const refresh = async () => { try { data = await loadAll(true); draw(); } catch (e) { if (!isAbort(e)) console.warn(e); } };
    const soon = debounce(refresh, 250);
    const retry = async (sha) => { try { await api.post('/content/files/' + (sha ? seg(sha) + '/' : '') + 'retry', {}); toast(t('content.retry.done'), 'success'); } catch (e) { toast(e); } soon(); };

    function headline() {
      const c = data.overview;
      const state = contentState(c);
      const f = c.files;
      const open = f.queued + f.loading + f.failed + f.missing;
      const args = { open, size: fmt.bytes(c.space.openBytes), used: fmt.bytes(c.space.usedBytes), ready: f.ready };
      const settings = manage() ? { label: 'content.settings', icon: 'settings', onClick: () => ctx.navigate('#/verwaltung/einstellungen/content.files') } : null;
      const actions = state === 'empty' ? [can('updates.view') ? { label: 'content.toUpdates', icon: 'updates', kind: 'primary', onClick: () => ctx.navigate('#/updates') } : null] : [settings];
      if (state === 'waitingForRetry' && manage()) actions.unshift({ label: 'content.retry.all', icon: 'refresh', kind: 'primary', focus: 'retry', onClick: () => retry() });
      return { state, title: t('content.state.' + state, args), sub: t('content.state.' + state + '.text', args), actions };
    }

    function drawWork() {
      bars.clear();
      const f = data.overview.files;
      if (!data.loading.length && !data.failed.length) { replace(work); return; }
      const item = (x) => {
        const bar = progress({ value: x.receivedBytes, max: x.size, label: x.name });
        const text = h('span', { class: 'muted' }, t('content.loading.of', { done: fmt.bytes(x.receivedBytes), total: fmt.bytes(x.size) }));
        bars.set(x.sha256, { bar, text, size: x.size, name: x.name });
        return h('li', { class: 'sup-load' }, h('div', { class: 'sup-load-head' }, h('span', { class: 'sup-load-name' }, x.name), text), bar);
      };
      keepFocus(work, () => replace(work,
        data.loading.length ? card({ title: t('content.loading.title'), body: [h('ul', { class: 'sup-loads' }, data.loading.map(item)), f.queued ? h('p', { class: 'muted sup-load-more' }, t('content.loading.queued', { count: f.queued })) : null] }) : null,
        data.failed.length ? card({ title: t('content.failed.title', { count: f.failed }), actions: manage() ? [{ label: 'content.retry.all', icon: 'refresh', focus: 'retryAll', onClick: () => retry() }] : [], body: h('ul', { class: 'sup-loads' }, data.failed.map(x => h('li', { class: 'sup-load' },
          h('div', { class: 'sup-load-head' }, h('span', { class: 'sup-load-name' }, x.name), h('span', { class: 'muted' }, fmt.bytes(x.size))), h('p', {}, errorText(x.error), x.nextAttemptAt ? ' ' + t('content.failed.again', { when: moment(x.nextAttemptAt) }) : '')))) }) : null));
    }

    function drawTidy() {
      const { unusedFiles: count, unusedBytes } = data.overview;
      if (!manage()) return;
      keepFocus(tidy, () => replace(tidy, card({ title: t('content.cleanup.title'), body: h('div', { class: 'stack' }, h('p', {}, count ? t('content.cleanup.some', { count, size: fmt.bytes(unusedBytes) }) : t('content.cleanup.none')), h('p', { class: 'muted' }, t('content.cleanup.auto'))),
        actions: count ? [{ label: 'content.cleanup.preview', icon: 'trash', focus: 'cleanup', onClick: async () => {
          try { const r = await cleanup(); if (r) { toast(t('content.cleanup.done', { count: r.files, size: fmt.bytes(r.bytes) }), 'success'); await refresh(); list?.reload(); } } catch (e) { toast(e); }
        } }] : [] })));
    }

    let before = null;
    function draw() {
      const x = headline();
      if (before && before !== x.state) announce(x.title);
      before = x.state;
      keepFocus(head, () => replace(head, hero({ title: x.title, sub: x.sub, actions: x.actions, body: h('div', { class: 'space-wrap' }, spaceGraphic(data.overview.space), demoNote('content.demo')) }),
        spaceParts(data.overview.space).missing ? notice('warning', t('content.space.missing', { size: fmt.bytes(spaceParts(data.overview.space).missing) })) : null));
      drawWork();
      drawTidy();
    }

    let list = null;
    const makeList = () => (list = dataList({
      id: 'content.files', ctx, path: '/content/files', sort: '-requestedAt', label: t('content.list'), name: f => f.name,
      columns: [
        { key: 'name', label: 'content.column.name', primary: true, minWidth: 220, sort: true, wrap: true },
        { key: 'state', label: 'content.column.state', width: 150, hideBelow: 560, render: f => statusDot(FILE_TONE[f.state], t('content.file.' + f.state)), under: f => (f.state === 'ready' ? null : t('content.file.' + f.state)) },
        { key: 'size', label: 'content.column.size', width: 110, align: 'end', sort: true, render: f => fmt.bytes(f.size) },
        { key: 'readyAt', label: 'content.column.readyAt', width: 150, sort: true, hideBelow: 760, render: f => (f.readyAt ? fmt.dateTimeShort(f.readyAt) : '–') },
        { key: 'unusedSince', label: 'content.column.unusedSince', width: 150, sort: true, hidden: true, render: f => (f.unusedSince ? fmt.date(f.unusedSince) : '–') },
      ],
      filters: [{ name: 'state', type: 'multi', label: 'content.column.state', pinned: true, options: ['ready', 'loading', 'queued', 'failed', 'missing'].map(value => ({ value, text: t('content.file.' + value) })) },
        { name: 'unused', type: 'select', label: 'content.column.unused', options: [{ value: 'true', text: t('ui.common.yes') }, { value: 'false', text: t('ui.common.no') }] }],
      rowActions: f => (f.state === 'failed' && manage() ? [{ label: 'ui.common.retry', icon: 'refresh', onClick: () => retry(f.sha256) }] : []),
      empty: { icon: 'package', title: t('content.empty'), text: t('content.empty.text') },
    }));
    const again = debounce(() => list?.reload(), 1500);

    ctx.onDispose(live.on('content', (d) => {
      const known = d?.state === 'loading' && d.receivedBytes != null ? bars.get(d.sha256) : null;
      if (known) { known.bar.set(d.receivedBytes, known.size, known.name); known.text.textContent = t('content.loading.of', { done: fmt.bytes(d.receivedBytes), total: fmt.bytes(known.size) }); } else { soon(); if (d?.state !== 'loading') again(); }
    }));
    ctx.onDispose(live.onResync(soon));
    ctx.onQuery((q) => list?.applyQuery(q));
    const check = manage() && !store.info.demo ? [{ label: 'content.check', icon: 'shield', onClick: async () => { try { await api.post('/content/check', {}); toast(t('content.check.started'), 'success'); } catch (e) { toast(e); } } }] : [];
    // Dateinamen braucht nur, wer etwas Bestimmtes sucht
    const all = h('details', { class: 'more-fields is-first', open: Object.keys(ctx.query).length > 0, ontoggle: () => { if (all.open && !list) all.append(makeList()); } }, h('summary', {}, t('content.list.show')));
    if (all.open) all.append(makeList());
    el.append(pageHeader({ title: t('content.title'), subtitle: t('content.intro') }), head, work, tidy, card({ title: t('content.list'), actions: check, body: all }));
    draw();
  },
};
