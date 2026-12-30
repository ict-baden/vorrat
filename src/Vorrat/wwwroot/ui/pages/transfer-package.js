// SPDX-License-Identifier: MIT
// Ein Paket: Fortschritt, was als Nächstes zu tun ist, Dateien, Vorschläge für Freigaben, Begleitschein zum Drucken.

import { t, h, api, announce, breadcrumb, button, can, card, confirm, debounce, errorNotice, fmt, has, icon, isAbort, keepFocus, kv, live, notice, pageHeader, progress, replace, seg, statusDot, toast, tx } from '../kit.js';
import { fingerprint, hero, moment, sums, trouble } from './supply-common.js';
import { PHASES, packageProgress } from './transfer-model.js';
import { RIGHTS, packageHref, packageWho } from './transfer.js';

const path = (id) => '/transfer/packages/' + seg(id);
const title = (p) => t('transfer.package.' + p.direction, { number: p.counter ?? '–' });

/** Umfang eines Pakets in großen Zahlen. */
export const packageSums = (contents, bytes, extra = []) => sums([[t('transfer.sum.updates', { count: contents.updates }), fmt.integer(contents.updates)], [t('transfer.sum.size'), fmt.bytes(bytes)],
  contents.sources.length ? [t('transfer.sum.sources'), contents.sources.map(s => t('transfer.source.' + s)).join(', ')] : null, ...extra]);

/** Schritte mit Nummer, Überschrift und Text; state: done, now oder leer. */
const steps = (items, own) => h('ol', { class: ['pack-steps', own] }, items.map((x, i) => h('li', { class: x.state && 'is-' + x.state, 'aria-current': x.state === 'now' ? 'step' : undefined },
  h('span', { class: 'pack-n', 'aria-hidden': 'true' }, x.state === 'done' ? icon('check', { size: 14 }) : String(i + 1)), h('div', {}, h('strong', {}, x.title), x.text ? h('span', {}, x.text) : null, x.body))));

export default [{
  id: 'transfer.package', route: '/uebergabe/paket/:id', parent: 'transfer.start', permission: RIGHTS,
  async render(el, ctx) {
    const { id } = ctx.params;
    let p = await api.get(path(id), { signal: ctx.signal });
    let suggested = p.direction === 'import' && p.state === 'succeeded' ? (await api.get(path(id) + '/suggestions', { signal: ctx.signal })).items : [];
    const top = h('div');
    const more = h('div', { class: 'gap-top' });
    let bar = null;
    let barText = null;
    ctx.title(title(p));

    async function refresh() {
      try {
        const next = await api.get(path(id), { signal: ctx.signal, background: true });
        const same = next.state === p.state && next.phase === p.phase && next.state === 'running';
        const ended = p.state === 'running' && next.state !== 'running';
        p = next;
        if (same) { drawProgress(); return; }
        if (p.direction === 'import' && p.state === 'succeeded') suggested = (await api.get(path(id) + '/suggestions', { signal: ctx.signal, background: true })).items;
        draw();
        if (ended) announce(top.querySelector('h2')?.textContent || '');
      } catch (e) { if (!isAbort(e)) console.warn(e); }
    }
    const act = async (fn) => { try { await fn(); } catch (e) { toast(e); } await refresh(); };
    const cancel = () => act(async () => { if (await confirm({ title: t('transfer.cancel.title'), text: t('transfer.cancel.' + p.direction), confirmLabel: 'transfer.cancel' })) await api.post(path(id) + '/cancel', {}); });
    const slip = (kind) => button({ label: 'transfer.slip.open', icon: 'note', kind, onClick: () => ctx.navigate(packageHref(id) + '/begleitschein') });

    function drawProgress() {
      if (!bar) return;
      const { share, left } = packageProgress(p);
      const text = [t('transfer.progress', { share: fmt.percent(share) }), left ? t('transfer.progress.left', { time: fmt.duration(Math.max(60_000, Math.round(left / 60_000) * 60_000)) }) : null].filter(Boolean).join(' · ');
      bar.set(share, 1, text);
      barText.textContent = text;
    }

    function phases() {
      const list = PHASES[p.direction];
      const at = list.indexOf(p.phase);
      return steps(list.map((x, i) => ({ title: t('transfer.phase.' + x), text: t('transfer.phase.' + x + '.text'), state: i < at ? 'done' : i === at ? 'now' : null })));
    }

    function parts() {
      if (!p.parts?.length || p.location) return null;
      // Ein Verweis statt api.blob: Der Browser schreibt mehrere Gigabyte gleich auf die Platte und kann abgerissene Downloads fortsetzen.
      return h('ul', { class: 'sup-parts' }, p.parts.map(x => h('li', {}, icon('file', { size: 18 }), h('span', { class: 'part-name' }, x.name), h('span', { class: 'muted' }, fmt.bytes(x.size)),
        h('a', { class: 'btn', href: '/api/v1' + path(id) + '/parts/' + x.number, download: x.name }, icon('download'), h('span', { class: 'btn-label' }, t('transfer.download'))))));
    }

    function exportSteps() {
      const folder = p.location;
      return steps([
        { title: t(folder ? 'transfer.next.ready' : 'transfer.next.download'), text: folder ? t('transfer.next.ready.text') : t('transfer.next.download.text', { count: p.parts?.length || 1 }), body: folder ? h('p', {}, h('code', { class: 'mono' }, folder)) : parts() },
        { title: t('transfer.next.slip'), text: t('transfer.next.slip.text'), body: h('div', { class: 'row' }, slip()) },
        { title: t('transfer.next.carry'), text: t('transfer.next.carry.text') },
        { title: t('transfer.next.import'), text: t('transfer.next.import.text') },
      ], 'next-steps');
    }

    function suggestion(s) {
      const name = has('transfer.source.' + s.source) ? t('transfer.source.' + s.source) : s.source;
      const allowed = can('transfer.import') && (can('updates.approve') || can('updates.decline'));
      return card({ title: t('transfer.suggest.title', { source: name }), body: h('div', { class: 'stack' },
        h('div', {}, statusDot({ applied: 'good', suggested: 'warning', outdated: 'off' }[s.state], t('transfer.suggest.' + s.state))),
        s.state === 'suggested' ? h('p', {}, t('transfer.suggest.text', { name: p.peer?.name || '' })) : null, h('ul', { class: 'sup-lines' }, s.lines.map(x => h('li', {}, tx(x)))),
        s.state !== 'suggested' ? null : allowed ? h('div', { class: 'row' }, button({ label: 'transfer.suggest.apply', icon: 'check', kind: 'primary', focus: 'apply:' + s.source, onClick: () => act(async () => {
          if (!await confirm({ title: t('transfer.suggest.confirm'), text: t('transfer.suggest.confirmText'), confirmLabel: 'transfer.suggest.apply' })) return;
          const { notes } = await api.post(path(id) + '/suggestions/' + seg(s.source) + '/apply', {});
          toast(notes.map(n => tx(n)).join(' ') || t('ui.common.saved'), 'success');
        }) })) : notice('info', t('transfer.suggest.forbidden'))) });
    }

    function headline() {
      const again = { label: 'transfer.import.again', icon: 'refresh', kind: 'primary', onClick: () => ctx.navigate('#/uebergabe/einlesen') };
      if (p.state === 'running') {
        bar = progress({ value: 0, max: 1 });
        barText = h('p', { class: 'answer-text' });
        return h('div', { class: 'pack' }, hero({ title: t('transfer.running.' + p.direction), sub: t('transfer.running.' + p.direction + '.text'), body: h('div', { class: 'stack sup-hero-bar' }, bar, barText), actions: [p.phase === 'finishing' ? null : { label: 'transfer.cancel', icon: 'stop', focus: 'cancel', onClick: cancel }] }));
      }
      const resume = p.resumable && can('transfer.export') ? { label: 'transfer.resume', icon: 'play', kind: 'primary', focus: 'resume', onClick: () => act(() => api.post(path(id) + '/resume', {})) } : p.direction === 'import' && can('transfer.import') ? again : null;
      if (p.state === 'failed') return h('div', { class: 'card' }, trouble(p.error || {}, [resume]));
      if (p.state === 'cancelled') return hero({ title: t('transfer.cancelled'), sub: t('transfer.cancelled.' + p.direction), actions: [resume] });
      if (p.direction === 'export') return hero({ title: t('transfer.done.export'), sub: t('transfer.done.export.text', { who: packageWho(p) }) });
      return hero({ title: t('transfer.done.import', { count: p.newUpdates ?? 0 }), sub: t(p.newUpdates ? 'transfer.done.import.text' : 'transfer.done.import.none'), actions: [can('updates.view') ? { label: 'transfer.toUpdates', icon: 'updates', kind: 'primary', onClick: () => ctx.navigate('#/updates') } : null, slip()] });
    }

    function draw() {
      bar = null;
      keepFocus(top, () => replace(top, headline()));
      drawProgress();
      replace(more, p.state === 'running' && PHASES[p.direction].length > 1 ? card({ title: t('transfer.steps'), body: phases() }) : null,
        p.notes.length ? h('div', { class: 'stack package-notes' }, p.notes.map(n => notice('info', tx(n)))) : null, suggested.map(suggestion),
        p.direction === 'export' && p.state === 'succeeded' ? card({ title: t('transfer.next'), body: exportSteps() }) : null,
        card({ title: t('transfer.about'), body: h('div', { class: 'stack' }, packageSums(p.contents, p.packageBytes, p.newUpdates == null ? [] : [[t('transfer.sum.new'), fmt.integer(p.newUpdates)]]),
          kv([[t('transfer.column.name'), p.name], [t(p.direction === 'export' ? 'transfer.receiver' : 'transfer.sender'), p.peer?.name], [t('transfer.column.when'), moment(p.startedAt)], [t('transfer.column.by'), p.requestedBy?.name], p.direction === 'import' || !p.location ? null : [t('transfer.column.folder'), h('code', {}, p.location)]], { skipEmpty: true })) }));
    }

    el.append(breadcrumb([{ text: t('ui.nav.transfer'), href: '#/uebergabe' }, { text: title(p) }]), pageHeader({ title: title(p), subtitle: packageWho(p) }), top, more);
    draw();
    const soon = debounce(refresh, 100);
    ctx.onDispose(live.on('transfer', (d) => { if (d?.package === id) soon(); }));
    ctx.onDispose(live.onResync(soon));
  },
}, {
  id: 'transfer.slip', route: '/uebergabe/paket/:id/begleitschein', parent: 'transfer.start', permission: RIGHTS,
  async render(el, ctx) {
    const { id } = ctx.params;
    const n = await api.get(path(id) + '/note', { signal: ctx.signal });
    ctx.title(t('transfer.slip.title', { number: n.counter }));
    const party = (label, x) => h('div', {}, h('dt', {}, label), h('dd', {}, x ? x.name : t('transfer.slip.anyone')));
    const table = (heads, rows) => h('table', {}, h('thead', {}, h('tr', {}, heads.map(([label, num]) => h('th', { class: num && 'num', scope: 'col' }, t(label))))), h('tbody', {}, rows.map(r => h('tr', {}, r.map((c, i) => h('td', { class: heads[i][1] && 'num' }, c))))));
    el.append(breadcrumb([{ text: t('ui.nav.transfer'), href: '#/uebergabe' }, { text: n.name, href: packageHref(id) }, { text: t('transfer.slip.name') }]),
      pageHeader({ title: t('transfer.slip.name'), subtitle: t('transfer.slip.intro'), actions: [{ label: 'transfer.slip.print', icon: 'file', kind: 'primary', onClick: () => window.print() }] }),
      h('article', { class: 'slip' }, h('div', { class: 'slip-head' }, h('div', {}, h('h2', {}, t('transfer.slip.name')), h('p', { class: 'muted' }, n.name)), h('div', { class: 'slip-number' }, t('transfer.slip.number'), h('strong', {}, String(n.counter)), fmt.dateTimeShort(n.createdAt))),
        h('dl', { class: 'sup-sum' }, party(t('transfer.sender'), n.sender), party(t('transfer.receiver'), n.receiver), h('div', {}, h('dt', {}, t('transfer.sum.updates', { count: n.contents.updates })), h('dd', {}, fmt.integer(n.contents.updates))), h('div', {}, h('dt', {}, t('transfer.sum.size')), h('dd', {}, fmt.bytes(n.totalBytes)))),
        h('h3', {}, t('transfer.slip.fingerprint', { name: n.sender.name })), h('p', { class: 'small' }, t('transfer.slip.fingerprintText')), fingerprint(n.sender.fingerprint),
        h('h3', {}, t('transfer.slip.files')), table([['transfer.column.name'], ['transfer.column.size', true]], n.parts.map(x => [x.name, fmt.bytes(x.size)])),
        h('p', { class: 'small slip-sum' }, t('transfer.slip.checksum')), h('p', { class: 'slip-check' }, n.checksum),
        h('div', { class: 'slip-signs' }, n.signatures.map(s => h('div', {}, t('transfer.signature.' + s), h('br'), t('transfer.slip.sign')))),
        h('h3', {}, t('transfer.slip.updates')), table([['transfer.slip.kb'], ['transfer.slip.update']], n.updates.map(u => [u.kb ? 'KB' + u.kb : '–', u.title || t('transfer.slip.unknown')]))));
  },
}];

/** Fehler beim Ansehen oder Beginnen: bekannte mit Rat, alle anderen wie sonst auch. */
export const problemBox = (e, actions) => (e?.key?.startsWith('transfer.') || e?.key === 'content.diskFull' ? trouble(e, actions) : errorNotice(e));
