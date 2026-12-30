// SPDX-License-Identifier: MIT
// Andere Server: der eigene Fingerabdruck, wem dieser Server vertraut, Schlüssel und Bestandslisten austauschen.

import { t, h, api, button, can, card, chip, confirm, debounce, dialog, download, emptyState, fileDrop, fmt, icon, isAbort, keepFocus, live, menu, notice, pageHeader, prompt, replace, seg, statusDot, toast } from '../kit.js';
import { fingerprint, options } from './supply-common.js';
import { RIGHTS } from './transfer.js';

const path = (p) => '/transfer/peers/' + seg(p.id);

/** Nimmt eine Schlüsseldatei oder Bestandsliste an und liefert den Server daraus. */
export const addPeer = async (file) => api.post('/transfer/peers', file, { headers: { 'Content-Type': 'application/octet-stream' } });

/**
 * Fingerabdruck vergleichen: groß, mit Anleitung, und erst nach einer ausdrücklichen Antwort geht es weiter.
 * @param {{name: string, fingerprint: string}} peer
 * @param {(same: boolean) => void} onAnswer
 */
export function compare(peer, onAnswer) {
  const warning = h('div');
  return h('div', { class: 'stack' }, h('p', { class: 'compare-text', tabindex: '-1' }, t('transfer.compare.text', { name: peer.name })), fingerprint(peer.fingerprint),
    h('ul', { class: 'plain-list' }, ['phone', 'paper', 'never'].map(k => h('li', {}, t('transfer.compare.' + k)))),
    options({ name: 'same', legend: t('transfer.compare.question'), value: null, options: [{ value: 'yes', icon: 'success', title: t('transfer.compare.yes') }, { value: 'no', icon: 'block', title: t('transfer.compare.no') }],
      onChange: (v) => { replace(warning, v === 'no' ? notice('error', t('transfer.compare.noText')) : null); onAnswer(v === 'yes'); } }), warning);
}

/** Dialog zum Bestätigen eines Absenders. true, wenn er danach gilt. */
export async function trustPeer(peer) {
  let same = null;
  return await dialog({
    title: t('transfer.compare.title', { name: peer.name }), icon: 'shield', size: 'wide', body: compare(peer, (x) => { same = x; }), isDirty: () => false, initialFocus: '.compare-text', // sonst rückt die Frage ins Bild und die Ziffern hinaus
   
    actions: [{ label: 'ui.common.cancel', value: false }, { label: 'transfer.trust', kind: 'primary', submit: true, onClick: async (d) => {
      if (!same) { d.setError(notice('warning', t(same === null ? 'transfer.compare.missing' : 'transfer.compare.noText'))); return false; }
      await api.post(path(peer) + '/trust', { fingerprint: peer.fingerprint });
      return true;
    } }],
  }).closed === true;
}

export default {
  id: 'transfer.peers', route: '/uebergabe/partner', nav: { section: 'transfer', label: 'transfer.nav.peers', icon: 'shield', order: 40, permission: RIGHTS },
  async render(el, ctx) {
    const mayImport = can('transfer.import');
    const mayAccept = mayImport && can('updates.approve') && can('updates.decline');
    const load = async (background) => (await api.get('/transfer/peers', { signal: ctx.signal, background })).items;
    const [{ identity }, first] = await Promise.all([api.get('/transfer', { signal: ctx.signal }), load(false)]);
    let peers = first;
    const list = h('div');
    const refresh = async () => { try { peers = await load(true); draw(); } catch (e) { if (!isAbort(e)) console.warn(e); } };
    /** Führt eine Änderung aus und zeigt den neuen Stand. */
    const act = async (fn, done) => { try { if (await fn() !== false && done) toast(done, 'success'); } catch (e) { toast(e); } await refresh(); };

    const revoke = (p) => act(async () => await confirm({ title: t('transfer.revoke.title', { name: p.name }), text: t('transfer.revoke.text'), confirmLabel: 'transfer.revoke', danger: true }) ? api.post(path(p) + '/revoke', {}) : false);
    const rename = (p) => act(async () => { const name = await prompt({ title: t('transfer.rename'), label: 'transfer.name', value: p.name, maxLength: 80 }); return name && name !== p.name ? api.patch(path(p), { name }, { version: p.version }) : false; });
    const remove = (p) => act(async () => await confirm({ title: t('transfer.remove.title', { name: p.name }), text: t('transfer.remove.text'), confirmLabel: 'ui.common.remove', danger: true }) ? api.del(path(p), { version: p.version }) : false);
    const accept = (p) => act(async () => await confirm({ title: t(p.acceptApprovals ? 'transfer.accept.offTitle' : 'transfer.accept.onTitle', { name: p.name }), text: t(p.acceptApprovals ? 'transfer.accept.offText' : 'transfer.accept.onText'), confirmLabel: 'ui.common.save' })
      ? api.patch(path(p), { acceptApprovals: !p.acceptApprovals }, { version: p.version }) : false, t('ui.common.saved'));

    function item(p) {
      const more = /** @type {HTMLButtonElement} */ (button({ icon: 'more', title: 'ui.table.moreActions', kind: 'ghost', size: 'small', focus: 'more:' + p.id, onClick: () => menu(more, [
        { label: 'transfer.rename', icon: 'edit', onClick: () => rename(p) }, p.trusted && mayAccept ? { label: p.acceptApprovals ? 'transfer.accept.off' : 'transfer.accept.on', icon: 'success', onClick: () => accept(p) } : null,
        p.trusted && mayImport ? { label: 'transfer.revoke', icon: 'block', danger: true, onClick: () => revoke(p) } : null, !p.trusted && mayImport ? { label: 'ui.common.remove', icon: 'trash', danger: true, onClick: () => remove(p) } : null].filter(Boolean)) }));
      const facts = [p.lastImported ? t('transfer.peer.lastImported', { number: p.lastImported }) : null, p.lastExported ? t('transfer.peer.lastExported', { number: p.lastExported }) : null, p.inventoryAt ? t('transfer.peer.inventory', { when: fmt.date(p.inventoryAt) }) : null].filter(Boolean);
      return h('section', { class: 'card peer' }, h('div', { class: 'peer-head' }, h('span', { class: 'page-icon' }, icon('layers', { size: 20 })), h('div', {}, h('h3', {}, p.name), p.trusted ? statusDot('good', t('transfer.peer.trusted')) : statusDot('warning', t('transfer.peer.unknown'))), more),
        h('div', {}, h('p', { class: 'finger-label' }, t('transfer.fingerprint')), fingerprint(p.fingerprint, { small: true, label: t('transfer.fingerprintOf', { name: p.name }) })),
        facts.length ? h('ul', { class: 'plain-list' }, facts.map(x => h('li', {}, x))) : null,
        p.trusted ? h('p', { class: 'muted small' }, t('transfer.peer.trustedBy', { name: p.trustedBy?.name || '–', when: fmt.date(p.trustedAt) })) : h('p', { class: 'muted small' }, t('transfer.peer.unknownText')),
        p.acceptApprovals ? h('div', {}, chip(t('transfer.accept.chip'), { tone: 'accent', icon: 'success' })) : null,
        !p.trusted && mayImport ? h('div', { class: 'peer-foot' }, button({ label: 'transfer.trust.start', icon: 'shield', kind: 'primary', focus: 'trust:' + p.id, onClick: () => act(() => trustPeer(p), t('transfer.trust.done', { name: p.name })) })) : null);
    }
    const drop = () => fileDrop({ accept: ['.vorrat'], compact: true, text: t('transfer.peer.drop'), onFiles: ([file]) => act(async () => { const p = await addPeer(file); toast(t(p.inventoryAt ? 'transfer.peer.inventoryAdded' : 'transfer.peer.added', { name: p.name }), 'success'); }) });
    function draw() {
      keepFocus(list, () => replace(list, peers.length ? h('div', { class: 'peer-list' }, [...peers].sort((a, b) => Number(b.trusted) - Number(a.trusted) || a.name.localeCompare(b.name)).map(item)) : card({ body: emptyState({ compact: true, icon: 'shield', title: t('transfer.peers.empty'), text: t('transfer.peers.empty.text') }) })));
    }
    const get = (p) => download(p, { signal: ctx.signal }).catch(toast);
    el.append(pageHeader({ title: t('transfer.nav.peers'), subtitle: t('transfer.peers.intro') }),
      card({ title: t('transfer.own.title', { name: identity.name }), body: h('div', { class: 'stack' }, h('p', {}, t('transfer.own.text')), fingerprint(identity.fingerprint),
        h('div', { class: 'row' }, button({ label: 'transfer.own.key', icon: 'key', onClick: () => get('/transfer/identity/file') }), mayImport ? button({ label: 'transfer.own.inventory', icon: 'list', onClick: () => get('/transfer/inventory') }) : null),
        h('p', { class: 'muted small' }, t(mayImport ? 'transfer.own.help' : 'transfer.own.keyHelp'))) }),
      h('h2', { class: 'section-label' }, t('transfer.peers.title')), h('div', { class: 'stack' }, list, drop()));
    draw();
    const soon = debounce(refresh, 300);
    ctx.onDispose(live.on('transfer', (d) => { if (d?.peer) soon(); }));
    ctx.onDispose(live.onResync(soon));
  },
};
