// SPDX-License-Identifier: MIT
// Assistent „Updates ausgeben“: für wen, was, wohin, prüfen.

import { t, h, api, breadcrumb, can, card, field, fileDrop, fmt, icon, isAbort, loading, notice, pageHeader, replace, toast, wizard } from '../kit.js';
import { fingerprint, moment, options, trouble } from './supply-common.js';
import { PART_SIZES, fits } from './transfer-model.js';
import { packageHref } from './transfer.js';
import { packageSums, problemBox } from './transfer-package.js';
import { addPeer } from './transfer-peers.js';

const GIGABYTE = 1024 ** 3;

export default {
  id: 'transfer.export', route: '/uebergabe/ausgeben', parent: 'transfer.start', permission: 'transfer.export', narrow: true,
  async render(el, ctx) {
    const get = (path) => api.get(path, { signal: ctx.signal });
    const [overview, peers, folders] = await Promise.all([get('/transfer'), get('/transfer/peers').then(x => x.items), get('/transfer/folders').then(x => x.items)]);
    /** Eingaben über alle Schritte hinweg. */
    const plan = { peer: '', content: 'all', sources: [], folder: '', size: 'one', own: 25 };
    let estimate = null;
    const peerOf = () => peers.find(p => p.id === plan.peer) || null;
    const partBytes = () => (plan.size === 'own' ? Math.round(plan.own * GIGABYTE) : PART_SIZES.find(x => x.id === plan.size).bytes);
    const body = () => ({ peerId: plan.peer || null, content: plan.content, sources: plan.sources, partBytes: partBytes(), folder: plan.folder || null });

    /** Schätzt neu und zeigt das Ergebnis; ältere Antworten zählen nicht mehr. */
    let asked = 0;
    async function measure(box, show) {
      const mine = ++asked;
      estimate = null;
      replace(box, loading(t('transfer.export.measuring')));
      try {
        const e = await api.post('/transfer/exports/estimate', body(), { signal: ctx.signal });
        if (mine !== asked) return;
        estimate = e;
        replace(box, show(e));
      } catch (e) { if (!isAbort(e) && mine === asked) replace(box, problemBox(e)); }
    }
    const missing = (e) => trouble({ code: 'VOR-6009', key: 'transfer.filesMissing', args: { count: e.missingFiles } }, [can('sync.manage') || can('updates.view') ? { label: 'content.show', icon: 'package', onClick: () => ctx.navigate('#/abgleich/dateien') } : null]);

    function receiver() {
      const box = h('div', { class: 'stack' });
      const about = h('div');
      const say = () => { const p = peerOf(); replace(about, !p ? null : p.inventoryAt ? notice('success', t('transfer.export.hasInventory', { name: p.name, when: moment(p.inventoryAt) })) : notice('info', t(p.lastExported ? 'transfer.export.sinceLast' : 'transfer.export.noInventory', { name: p.name, number: p.lastExported ?? 0 }))); };
      const draw = () => {
        replace(box, options({
          name: 'peer', legend: t('transfer.export.forWhom'), value: plan.peer, onChange: (v) => { plan.peer = v; if (!v) plan.content = 'all'; else if (peerOf().inventoryAt || peerOf().lastExported) plan.content = 'missing'; say(); },
          options: [...peers.map(p => ({ value: p.id, icon: 'layers', title: p.name, text: p.lastExported ? t('transfer.peer.lastExported', { number: p.lastExported }) : t('transfer.export.firstTime') })), { value: '', icon: 'help', title: t('transfer.export.nobody'), text: t('transfer.export.anyone') }],
        }), about, fileDrop({ accept: ['.vorrat'], compact: true, text: t('transfer.export.addPeer'), onFiles: async ([file]) => {
          try {
            const p = await addPeer(file);
            const at = peers.findIndex(x => x.id === p.id);
            if (at < 0) peers.push(p); else peers[at] = p;
            Object.assign(plan, { peer: p.id, content: p.inventoryAt || p.lastExported ? 'missing' : 'all' });
            toast(t(p.inventoryAt ? 'transfer.peer.inventoryAdded' : 'transfer.peer.added', { name: p.name }), 'success');
            draw();
          } catch (e) { toast(e); }
        } }));
        say();
      };
      draw();
      return box;
    }

    function what() {
      const result = h('div', { 'aria-live': 'polite' });
      const show = () => measure(result, (e) => (e.missingFiles ? missing(e) : h('div', { class: 'stack' }, packageSums(e.contents, e.packageBytes, e.leftOutBytes ? [[t('transfer.sum.leftOut'), fmt.bytes(e.leftOutBytes)]] : []),
        e.contents.updates ? null : notice('info', t('transfer.export.nothing')))));
      const p = peerOf();
      const extra = overview.sources.filter(s => s.optional && (s.name !== 'approvals' || can('updates.view')));
      show();
      return h('div', { class: 'stack' }, options({
        name: 'content', legend: t('transfer.export.what'), value: plan.content, onChange: (v) => { plan.content = v; show(); },
        options: [{ value: 'missing', icon: 'swap', title: t('transfer.export.missing'), text: p ? t('transfer.export.missing.text', { name: p.name }) : t('transfer.export.missing.needsPeer'), disabled: !p }, { value: 'all', icon: 'package', title: t('transfer.export.all'), text: t('transfer.export.all.text') }],
      }), extra.map(s => h('label', { class: 'pick-card' }, h('input', { type: 'checkbox', class: 'check', name: 'source-' + s.name, checked: plan.sources.includes(s.name), onchange: (e) => { plan.sources = e.target.checked ? [...plan.sources, s.name] : plan.sources.filter(x => x !== s.name); show(); } }),
        h('span', { class: 'pick-text' }, h('strong', {}, t('transfer.export.with', { source: t('transfer.source.' + s.name) })), h('span', {}, t('transfer.export.with.' + s.name))))), result);
    }

    function where() {
      const bytes = estimate?.packageBytes ?? null;
      const about = h('div', { class: 'stack' });
      const own = /** @type {HTMLInputElement} */ (h('input', { type: 'number', class: 'input input-num', min: '1', max: '2000', step: '1', value: String(plan.own), oninput: () => { plan.own = Math.max(0.001, Number(own.value) || 1); say(); } }));
      const ownField = field(t('transfer.size.gigabytes'), own);
      const sizeBox = h('div', { class: 'stack' });
      const say = () => {
        const f = folders.find(x => x.path === plan.folder);
        ownField.hidden = plan.size !== 'own';
        const most = Math.min(partBytes() ?? Infinity, f?.maxFileBytes ?? Infinity);
        const count = bytes && Number.isFinite(most) ? Math.ceil(bytes / most) : 1;
        replace(about, f && !fits(f, bytes) ? notice('warning', t('transfer.where.full', { free: fmt.bytes(f.freeBytes), needed: fmt.bytes(bytes) })) : null, f?.maxFileBytes ? notice('info', t('transfer.where.fat32')) : null, bytes ? h('p', { class: 'demo-note' }, icon('file', { size: 16 }), h('span', {}, t('transfer.where.files', { count }))) : null);
      };
      replace(sizeBox, options({ name: 'size', legend: t('transfer.size.title'), value: plan.size, onChange: (v) => { plan.size = v; say(); }, options: PART_SIZES.map(x => ({ value: x.id, icon: x.icon, title: t('transfer.size.' + x.id), text: t('transfer.size.' + x.id + '.text') })) }), ownField);
      say();
      return h('div', { class: 'stack' }, options({
        name: 'folder', legend: t('transfer.where.title'), value: plan.folder, onChange: (v) => { plan.folder = v; say(); },
        options: [{ value: '', icon: 'download', title: t('transfer.where.download'), text: t('transfer.where.download.text') }, ...folders.map(f => ({ value: f.path, icon: 'save', title: f.path, text: f.available ? t('transfer.where.folder') : t('transfer.where.gone'), side: f.freeBytes == null ? null : t('transfer.where.free', { size: fmt.bytes(f.freeBytes) }), disabled: !f.available }))],
      }), !folders.length ? h('p', { class: 'muted small' }, t('transfer.where.none'), ' ', can('operations.settings') ? h('a', { href: '#/verwaltung/einstellungen/transfer.folders' }, t('transfer.where.setup')) : null) : null, sizeBox, about);
    }

    function check() {
      const result = h('div');
      const p = peerOf();
      measure(result, (e) => (e.missingFiles ? missing(e) : h('div', { class: 'stack' }, packageSums(e.contents, e.packageBytes, [[t('transfer.sum.files', { count: e.parts }), fmt.integer(e.parts)]]))));
      return h('div', { class: 'stack' }, h('p', {}, t('transfer.check.text', { number: overview.identity.lastCounter + 1, who: p ? t('transfer.to', { name: p.name }) : t('transfer.toAnyone') }), ' ', plan.folder ? t('transfer.check.folder', { folder: plan.folder }) : t('transfer.check.download')), result,
        h('section', { class: 'stack' }, h('h3', { class: 'card-title' }, t('transfer.check.fingerprint')), h('p', { class: 'muted' }, t('transfer.check.fingerprintText')), fingerprint(overview.identity.fingerprint)));
    }

    const wiz = wizard({
      finishLabel: 'transfer.export.do',
      steps: [
        { id: 'receiver', label: 'transfer.export.step.receiver', render: receiver },
        { id: 'what', label: 'transfer.export.step.what', render: what, next: () => { if (estimate && !estimate.missingFiles && (estimate.contents.updates || estimate.contents.revisions)) return true; if (estimate?.missingFiles) return false; toast(t(estimate ? 'transfer.export.nothing' : 'transfer.export.wait'), 'info'); return false; } },
        { id: 'where', label: 'transfer.export.step.where', render: where, next: () => { const f = folders.find(x => x.path === plan.folder); return !f || fits(f, estimate?.packageBytes); } },
        { id: 'check', label: 'transfer.export.step.check', render: check },
      ],
      onFinish: async () => { const p = await api.post('/transfer/exports', body()); ctx.navigate(packageHref(p.id)); },
    });
    el.append(breadcrumb([{ text: t('ui.nav.transfer'), href: '#/uebergabe' }, { text: t('transfer.export.title') }]), pageHeader({ title: t('transfer.export.title'), subtitle: t('transfer.export.intro') }), card({ body: wiz }));
  },
};
