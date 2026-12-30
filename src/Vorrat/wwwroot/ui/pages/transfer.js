// SPDX-License-Identifier: MIT
// Übergabe: der Weg eines Pakets als Bild, die beiden Assistenten, laufende und frühere Pakete.

import { t, h, api, button, can, card, dataList, debounce, fmt, icon, isAbort, keepFocus, live, pageHeader, registerCommand, replace, seg, statusDot } from '../kit.js';
import { demoNote, moment } from './supply-common.js';
import { transferScene } from './supply-art.js';
import { packageProgress } from './transfer-model.js';

/** Rechte, mit denen es die Übergabe gibt. */
export const RIGHTS = ['transfer.export', 'transfer.import'];
const TONE = { running: 'busy', succeeded: 'good', failed: 'critical', cancelled: 'off' };

/** Adresse eines Pakets. */
export const packageHref = (id) => '#/uebergabe/paket/' + seg(id);

/** Ausgegeben oder eingelesen, von wem oder für wen. */
export const packageWho = (p) => (p.direction === 'export' ? (p.peer ? t('transfer.to', { name: p.peer.name }) : t('transfer.toAnyone')) : t('transfer.from', { name: p.peer?.name || '?' }));

/** Zustand eines Pakets als Punkt mit Text. */
export const packageState = (p) => statusDot(TONE[p.state], p.state === 'running' ? t('transfer.state.runningShare', { share: fmt.percent(packageProgress(p).share) }) : t('transfer.state.' + p.direction + '.' + p.state));

const way = (o) => h('a', { class: ['big-way', o.main && 'is-main'], href: o.href }, h('span', { class: 'big-way-icon' }, icon(o.icon, { size: 24 })), h('span', {}, h('strong', {}, t(o.title)), h('span', {}, t(o.text))), icon('chevronRight', { size: 20 }));

export default {
  id: 'transfer.start', route: '/uebergabe', nav: { section: 'transfer', label: 'transfer.nav.start', icon: 'package', order: 10, permission: RIGHTS },
  async render(el, ctx) {
    // Wer von Microsoft holt, steht im Büro; wer nur einliest, im Werk. Ohne das Recht dazu zählt, was man hier tun darf.
    const offline = can('sync.manage') ? (await api.get('/sync', { signal: ctx.signal })).mode === 'offline' : !can('transfer.export');
    const picture = h('div', { class: 'card sup-hero sup-hero-wide' });
    const running = h('div');
    const drawPicture = (moving) => {
      if (picture.dataset.moving === String(moving)) return;
      picture.dataset.moving = String(moving);
      replace(picture, transferScene({ here: offline ? 'plant' : 'office', moving, you: t('transfer.scene.you'), labels: ['office', 'carrier', 'plant'].map(k => ({ title: t('transfer.scene.' + k), text: t('transfer.scene.' + k + '.text') })) }));
    };
    async function refresh() {
      try {
        const { items } = await api.get('/transfer/packages', { query: { 'filter.state': 'running', limit: 1 }, signal: ctx.signal, background: true });
        const p = items[0];
        drawPicture(!!p);
        keepFocus(running, () => replace(running, p ? card({ className: 'pack', body: h('div', { class: 'row' }, packageState(p), h('span', { class: 'grow' }, t('transfer.running.' + p.direction) + ' ' + packageWho(p)), button({ label: 'transfer.running.show', focus: 'running', onClick: () => ctx.navigate(packageHref(p.id)) })) }) : null));
      } catch (e) { if (!isAbort(e)) console.warn(e); }
    }
    const list = dataList({
      id: 'transfer.packages', ctx, path: '/transfer/packages', live: 'transfer', sort: '-startedAt', label: t('transfer.packages'), search: false, name: p => p.name, href: p => packageHref(p.id),
      columns: [
        { key: 'name', label: 'transfer.column.package', primary: true, minWidth: 220, wrap: true, render: p => t('transfer.package.' + p.direction, { number: p.counter ?? '–' }) + ' ' + packageWho(p) },
        { key: 'state', label: 'transfer.column.state', width: 150, render: packageState, hideBelow: 520, under: packageState },
        { key: 'updates', label: 'transfer.column.updates', width: 110, align: 'end', hideBelow: 820, render: p => fmt.integer(p.contents.updates) },
        { key: 'packageBytes', label: 'transfer.column.size', width: 110, align: 'end', hideBelow: 640, render: p => fmt.bytes(p.packageBytes) },
        { key: 'startedAt', label: 'transfer.column.when', width: 190, sort: true, sortDesc: true, hideBelow: 700, render: p => moment(p.startedAt), under: p => moment(p.startedAt) },
      ],
      filters: [
        { name: 'direction', type: 'select', label: 'transfer.column.direction', pinned: true, options: ['export', 'import'].map(value => ({ value, text: t('transfer.direction.' + value) })) },
        { name: 'state', type: 'multi', label: 'transfer.column.state', options: ['running', 'succeeded', 'failed', 'cancelled'].map(value => ({ value, text: t('transfer.state.' + value) })) },
        { name: 'startedAt', type: 'period', label: 'transfer.column.when' },
      ],
      empty: { icon: 'package', title: t('transfer.empty'), text: t(offline ? 'transfer.empty.plant' : 'transfer.empty.office') },
    });
    ctx.onQuery(list.applyQuery);
    const soon = debounce(refresh, 300);
    ctx.onDispose(live.on('transfer', soon));
    ctx.onDispose(live.onResync(soon));
    const out = can('transfer.export') ? way({ href: '#/uebergabe/ausgeben', icon: 'upload', title: 'transfer.export.title', text: 'transfer.export.text', main: !offline }) : null;
    const into = can('transfer.import') ? way({ href: '#/uebergabe/einlesen', icon: 'download', title: 'transfer.import.title', text: 'transfer.import.text', main: offline }) : null;
    drawPicture(false);
    el.append(pageHeader({ title: t('ui.nav.transfer'), subtitle: t('transfer.intro') }), picture, h('div', { class: 'big-ways' }, offline ? [into, out] : [out, into]), running, card({ title: t('transfer.packages'), body: [demoNote('transfer.demo'), list] }));
    await refresh();
  },
};

registerCommand({ id: 'transfer.export', order: 50, label: 'transfer.export.title', icon: 'upload', permission: 'transfer.export', href: '#/uebergabe/ausgeben' });
registerCommand({ id: 'transfer.import', order: 51, label: 'transfer.import.title', icon: 'download', permission: 'transfer.import', href: '#/uebergabe/einlesen' });
