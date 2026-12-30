// SPDX-License-Identifier: MIT
// Assistent „Updates einlesen“: Paket wählen oder hochladen, Absender vergleichen, Inhalt ansehen, einlesen.

import { t, h, api, announce, breadcrumb, button, can, card, download, emptyState, fileDrop, fmt, isAbort, notice, pageHeader, progress, replace, seg, toast, upload, wizard } from '../kit.js';
import { fingerprint, moment, options, trouble } from './supply-common.js';
import { checkSelection } from './transfer-model.js';
import { packageHref } from './transfer.js';
import { packageSums, problemBox } from './transfer-package.js';
import { compare } from './transfer-peers.js';

/** Größe eines Stücks beim Hochladen. Nimmt der Server so große Anfragen nicht an, werden sie kleiner, bis zur kleinsten Grenze, die er kennt. */
const PIECE = 16 * 1024 * 1024;
const SMALLEST = 1024 * 1024;

export default {
  id: 'transfer.import', route: '/uebergabe/einlesen', parent: 'transfer.start', permission: 'transfer.import', narrow: true,
  async render(el, ctx) {
    let folders = (await api.get('/transfer/folders', { signal: ctx.signal })).items;
    const found = () => folders.flatMap(f => f.packages.map(p => ({ ...p, folder: f.path }))).sort((a, b) => b.modifiedAt.localeCompare(a.modifiedAt));
    /** Woher das Paket kommt: Weg auf dem Server oder ausgewählte Dateien, danach die Kennung des Uploads. */
    const source = { location: found()[0]?.location || '', files: /** @type {File[]} */ ([]), uploadId: null };
    let preview = null;
    let same = null;
    let sending = null;
    ctx.guard(() => !!sending);
    ctx.onDispose(() => { sending?.abort(); if (source.uploadId && !preview?.started) api.del('/transfer/uploads/' + seg(source.uploadId), { background: true }).catch(() => {}); });

    const problems = h('div');
    const inspect = async () => { preview = await api.post('/transfer/imports/inspect', source.uploadId ? { uploadId: source.uploadId } : { location: source.location }, { signal: ctx.signal }); same = null; };

    /** Lädt die Dateien Stück für Stück hoch; nach einer Störung geht es dort weiter, wo sie aufgehört hat. */
    async function send(box) {
      const total = source.files.reduce((sum, f) => sum + f.size, 0);
      const bar = progress({ value: 0, max: total });
      const text = h('p', { class: 'muted' });
      sending = new AbortController();
      const { signal } = sending;
      replace(box, h('div', { class: 'stack pack' }, h('strong', {}, t('transfer.upload.running')), bar, text, h('div', {}, button({ label: 'transfer.upload.stop', icon: 'stop', onClick: () => sending?.abort() }))));
      const show = (done) => { bar.set(done, total, t('transfer.upload.running')); text.textContent = t('transfer.upload.of', { done: fmt.bytes(done), total: fmt.bytes(total) }); };
      show(0);
      try {
        const state = source.uploadId ? await api.get('/transfer/uploads/' + seg(source.uploadId), { signal }) : await api.post('/transfer/uploads', { files: source.files.map(f => ({ name: f.name, size: f.size })) }, { signal });
        source.uploadId = state.id;
        let before = 0;
        let size = PIECE;
        for (const [i, file] of source.files.entries()) {
          for (let at = state.files[i].received; at < file.size;) {
            const piece = file.slice(at, at + size);
            const from = before + at;
            let r;
            try { r = await upload('/transfer/uploads/' + seg(state.id) + '/files/' + i, piece, { method: 'PUT', query: { offset: at }, signal, headers: { 'Content-Type': 'application/octet-stream' }, onProgress: (sent) => show(from + sent) }); } catch (e) {
              if (e.status !== 413 || size <= SMALLEST) throw e;
              size = Math.max(SMALLEST, size / 4);
              continue;
            }
            at = r.received;
          }
          before += file.size;
          show(before);
        }
        announce(t('transfer.upload.done'));
      } finally { sending = null; }
    }

    // ----- 1. Paket -----
    const chosen = h('div', { class: 'stack' });
    /** Die ausgewählten Dateien, oder was an ihnen nicht stimmt. */
    function drawChosen() {
      const { files } = source;
      if (!files.length) { replace(chosen); return; }
      const c = checkSelection(files);
      const bytes = files.reduce((sum, f) => sum + f.size, 0);
      replace(chosen, c.ok ? notice('success', t('transfer.upload.chosen', { name: c.stem, count: files.length, size: fmt.bytes(bytes) })) : notice('warning', t('transfer.upload.' + c.reason, { missing: fmt.list(c.missing) })));
    }
    function choose() {
      const box = h('div', { class: 'stack' });
      function draw() {
        const list = found();
        replace(box,
          list.length ? options({ name: 'location', legend: t('transfer.import.found'), value: source.files.length ? null : source.location, onChange: (v) => { Object.assign(source, { location: v, files: [] }); drawChosen(); },
            options: list.map(p => ({ value: p.location, icon: 'package', title: p.name, text: p.folder + ' · ' + moment(p.modifiedAt) + (p.files > 1 ? ' · ' + t('transfer.where.files', { count: p.files }) : ''), side: fmt.bytes(p.bytes) })) })
            : folders.length ? emptyState({ compact: true, icon: 'folder', title: t('transfer.import.nothing'), text: t('transfer.import.nothing.text', { folders: fmt.list(folders.map(f => f.path)) }), actions: [{ label: 'transfer.import.look', icon: 'refresh', onClick: look }] }) : null,
          list.length ? h('div', {}, button({ label: 'transfer.import.look', icon: 'refresh', kind: 'ghost', size: 'small', onClick: look })) : null,
          h('strong', {}, t(list.length || folders.length ? 'transfer.upload.or' : 'transfer.upload.title')),
          fileDrop({ accept: ['.vorrat'], multiple: true, text: t('transfer.upload.drop'), onFiles: (files) => {
            // noch ein Teil dazu, ohne die ersten zu verlieren
            const own = new Map([...source.files, ...files].map(f => [f.name, f]));
            const next = checkSelection([...own.values()]).reason === 'mixed' ? files : [...own.values()];
            Object.assign(source, { files: [...next].sort((a, b) => a.name.localeCompare(b.name)), uploadId: null, location: '' });
            for (const r of /** @type {NodeListOf<HTMLInputElement>} */ (box.querySelectorAll('input[name=location]'))) r.checked = false;
            drawChosen();
          } }), chosen, problems);
      }
      async function look() { try { folders = (await api.get('/transfer/folders', { signal: ctx.signal })).items; if (!source.location) source.location = found()[0]?.location || ''; draw(); } catch (e) { if (!isAbort(e)) toast(e); } }
      replace(problems);
      drawChosen();
      draw();
      return box;
    }
    async function leaveChoose() {
      replace(problems);
      try {
        if (source.files.length) {
          if (!checkSelection(source.files).ok) return false;
          await send(chosen);
        } else if (!source.location) { replace(problems, notice('warning', t('transfer.import.choose'))); return false; }
        await inspect();
        return true;
      } catch (e) {
        if (isAbort(e)) { replace(chosen, notice('info', t('transfer.upload.stopped'))); return false; }
        drawChosen();
        replace(problems, problemBox(e));
        problems.scrollIntoView({ block: 'nearest' });
        return false;
      }
    }

    // ----- 2. Absender -----
    function sender() {
      replace(problems);
      const p = preview.sender;
      if (p.trusted) return h('div', { class: 'stack' }, notice('success', t('transfer.sender.known', { name: p.name, when: fmt.date(p.trustedAt), by: p.trustedBy?.name || '–' })), h('p', { class: 'finger-label' }, t('transfer.fingerprint')), fingerprint(p.fingerprint, { small: true }));
      // Der Assistent setzt den Fokus auf die erste Eingabe; hier sollen zuerst die Ziffern zu sehen sein.
      requestAnimationFrame(() => /** @type {HTMLElement} */ (el.ownerDocument.querySelector('.compare-text'))?.focus());
      return h('div', { class: 'stack' }, notice('info', t('transfer.sender.new', { name: p.name })), compare(p, (x) => { same = x; replace(problems); }), problems);
    }
    async function leaveSender() {
      if (preview.sender.trusted) return true;
      if (!same) { replace(problems, notice('warning', t(same === null ? 'transfer.compare.missing' : 'transfer.compare.stop'))); return false; }
      await api.post('/transfer/peers/' + seg(preview.sender.id) + '/trust', { fingerprint: preview.sender.fingerprint });
      await inspect();
      return true;
    }

    // ----- 3. Inhalt -----
    function contents() {
      const p = preview;
      const bad = p.problems.length > 0;
      const help = (x) => (x.key === 'transfer.baseMissing' ? { label: 'transfer.own.inventory', icon: 'list', onClick: () => download('/transfer/inventory').catch(toast) } : x.key === 'content.diskFull' && can('sync.manage') ? { label: 'content.show', icon: 'package', onClick: () => ctx.navigate('#/abgleich/dateien') } : null);
      return h('div', { class: 'stack' }, p.problems.map(x => trouble(x, [help(x)])), h('p', {}, t('transfer.contents.text', { number: p.counter, name: p.sender.name, when: moment(p.createdAt) })), packageSums(p.contents, p.packageBytes),
        p.receiver ? h('p', { class: 'muted' }, t('transfer.contents.receiver', { name: p.receiver.name })) : null, bad ? null : notice('info', t('transfer.contents.what')), problems);
    }

    const wiz = wizard({
      finishLabel: 'transfer.import.do',
      steps: [
        { id: 'choose', label: 'transfer.import.step.choose', render: choose, next: leaveChoose },
        { id: 'sender', label: 'transfer.import.step.sender', render: sender, next: leaveSender },
        { id: 'contents', label: 'transfer.import.step.contents', render: contents, next: () => { replace(problems); if (!preview.problems.length) return true; replace(problems, notice('warning', t('transfer.import.blocked'))); return false; } },
      ],
      onFinish: async () => {
        try {
          const p = await api.post('/transfer/imports', source.uploadId ? { uploadId: source.uploadId } : { location: source.location });
          preview.started = true;
          ctx.navigate(packageHref(p.id));
        } catch (e) { if (isAbort(e)) return; replace(problems, problemBox(e)); }
      },
    });
    el.append(breadcrumb([{ text: t('ui.nav.transfer'), href: '#/uebergabe' }, { text: t('transfer.import.title') }]), pageHeader({ title: t('transfer.import.title'), subtitle: t('transfer.import.intro') }), card({ body: wiz }));
  },
};
