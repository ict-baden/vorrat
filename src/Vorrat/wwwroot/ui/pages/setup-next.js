// SPDX-License-Identifier: MIT
// Zweiter Teil der Einrichtung, schon angemeldet: wofür der Server da ist, Produkte, Zugang für Windows-Rechner, die nächsten drei Schritte.
// Läuft gleich nach dem Verwalterkonto und später noch einmal als Seite „Erste Schritte“.

import { t, h, api, button, card, copyButton, download, errorNotice, fmt, form, icon, isAbort, loading, notice, onLangChange, pageHeader, prefs, progress, registerCommand, registerTile, replace, store, toast, wizard } from '../kit.js';
import { setMe } from '../store.js';
import { gate } from '../session.js';
import { hero } from './supply-common.js';
import { linkArt } from './supply-art.js';
import { editConnection, setMode } from './sync-connection.js';
import { runShare } from './sync-model.js';
import { kindList, suggestions } from './sync-selection.js';
import { throwRest } from './security-users.js';

/** Vorliebe, die den Rest der Einrichtung offen hält: Kennung des Schritts. Fehlt sie, ist alles erledigt. */
const OPEN = 'firstSteps';
const PORT = 8531;
const remember = (step) => prefs.set(OPEN, step === 'done' ? null : step).catch((e) => { if (!isAbort(e)) console.warn(e); });

/** Adresse, die Rechner benutzen, aus dem ersten Namen des Zertifikats. */
export const addressFor = (names) => (names[0] ? 'https://' + (names[0].includes(':') ? '[' + names[0] + ']' : names[0]) + ':' + PORT : '');

const addressBox = (address) => h('div', { class: 'sup-address' }, icon('link', { size: 20 }), h('code', {}, address), copyButton(address));

/**
 * Der Assistent. onDone bekommt die Adresse der Seite, mit der es weitergeht.
 * @param {{start?: string, signal?: AbortSignal, onDone: (hash: string) => void, onStep?: (id: string) => void}} o
 * @returns {Promise<HTMLElement & {stop: () => void}>}
 */
async function assistant(o) {
  const [status, selection, access] = await Promise.all([api.get('/sync', { signal: o.signal }), api.get('/sync/selection', { signal: o.signal }), api.get('/operations/client-access', { signal: o.signal })]);
  const state = { mode: status.mode, selection, access, products: new Set(), kinds: new Set(), names: access.certificate?.names || access.suggestedNames || [] };
  let timer = null;
  const stop = () => { clearTimeout(timer); timer = null; };
  const enter = (id) => { stop(); o.onStep?.(id); };

  /** Übernimmt Produkte und Arten: was schon gewählt ist, sonst den Vorschlag. */
  function take(next) {
    state.selection = next;
    for (const [set, list] of /** @type {const} */ ([[state.products, next.products], [state.kinds, next.classifications]])) {
      set.clear();
      const own = list.filter(x => x.selected);
      for (const x of own.length ? own : list.filter(y => y.suggested)) set.add(x.id);
    }
  }
  take(selection);

  // ----- Wofür -----
  function use() {
    enter('use');
    const one = (mode, art) => h('label', { class: 'use-card' }, linkArt(art), h('span', { class: 'use-name' }, h('input', { type: 'radio', name: 'mode', value: mode, checked: state.mode === mode, onchange: () => { state.mode = mode; } }), t('setup.use.' + mode)), h('span', { class: 'muted' }, t('setup.use.' + mode + '.text')));
    return h('div', { class: 'stack' }, h('fieldset', { class: 'use-cards' }, h('legend', {}, t('setup.use.question')), one('online', 'ok'), one('offline', 'offline')), h('p', { class: 'muted small' }, t('setup.use.later')));
  }

  // ----- Produkte -----
  function products() {
    enter('products');
    const box = h('div', { class: 'stack' });
    const draw = () => {
      const kinds = h('span');
      const count = () => { kinds.textContent = t('setup.products.kinds', { count: state.kinds.size }); };
      count();
      replace(box, h('p', {}, t('setup.products.text')), suggestions(state.selection.products, state.products, () => {}),
        h('details', { class: 'more-fields' }, h('summary', {}, kinds), kindList(state.selection.classifications, state.kinds, count)), h('p', { class: 'muted small' }, t('setup.products.later')));
    };
    const failed = (e) => replace(box, errorNotice(e), h('p', {}, t('setup.products.failed')), h('div', { class: 'row' }, button({ label: 'ui.common.retry', icon: 'refresh', onClick: () => begin() }), button({ label: 'sync.connection.check', icon: 'globe', onClick: async () => { if (await editConnection()) begin(); } })));
    async function begin() {
      const bar = progress({ value: 0, max: 1, label: t('sync.running.categories') });
      bar.classList.add('is-open');
      const text = h('p', { class: 'muted' }, t('sync.running.preparing'));
      replace(box, h('div', { class: 'stack pack' }, h('strong', {}, t('sync.running.categories')), bar, text, h('p', { class: 'muted small' }, t('setup.products.loading'))));
      try {
        try { await api.post('/sync/runs', { scope: 'categories' }, { signal: o.signal }); } catch (e) { if (e.key !== 'sync.running') throw e; }
        await new Promise((resolve, reject) => {
          const look = async () => {
            try {
              const s = await api.get('/sync', { signal: o.signal });
              if (!s.current) { if (s.last?.state === 'failed' && s.last.error) reject(s.last.error); else resolve(null); return; }
              const share = runShare(s.current);
              bar.classList.toggle('is-open', share == null);
              if (share != null) { bar.set(share); text.textContent = t('sync.running.count', { done: s.current.done, total: s.current.total, size: fmt.bytes(s.current.receivedBytes) }); }
              timer = setTimeout(look, 1000);
            } catch (e) { reject(e); }
          };
          timer = setTimeout(look, 600);
        });
        take(await api.get('/sync/selection', { signal: o.signal }));
        if (box.isConnected) draw();
      } catch (e) { if (!isAbort(e)) failed(e); }
    }
    if (state.selection.products.length) draw(); else begin();
    return box;
  }
  async function saveProducts() {
    stop();
    if (!state.selection.products.length) return true; // die Liste kommt später; der Abgleich fragt dann danach
    const ids = (set) => [...set];
    const chosen = state.selection.products.concat(state.selection.classifications).filter(x => x.selected).map(x => x.id).sort().join();
    if (chosen !== [...ids(state.products), ...ids(state.kinds)].sort().join()) take(await api.put('/sync/selection', { products: ids(state.products), classifications: ids(state.kinds) }, { version: state.selection.version }));
    if (state.selection.configured && !store.info.demo) try { await api.post('/sync/runs', { scope: 'full' }); } catch (e) { if (e.key !== 'sync.running') throw e; }
    return true;
  }

  // ----- Zugang -----
  let names = null;
  function accessStep() {
    enter('access');
    const a = state.access;
    if (!a.editable) return h('div', { class: 'stack' }, h('p', {}, t('setup.access.text')), a.addresses.map(addressBox), notice('info', t('setup.access.configured')));
    const preview = h('div');
    const show = (list) => replace(preview, list?.length ? h('div', { class: 'stack' }, h('strong', {}, t('setup.access.address')), addressBox(addressFor(list))) : null);
    names = form({ values: { names: state.names }, onChange: (_, v) => { state.names = v.names; show(v.names); }, fields: [{ name: 'names', type: 'chips', label: 'setup.access.names', max: 50 }] });
    show(state.names);
    return h('div', { class: 'stack' }, h('p', {}, t('setup.access.text')), names, a.certificate ? null : notice('info', t('setup.access.names.help')), preview, a.certificate ? notice('success', t('setup.access.exists', { until: fmt.date(a.certificate.notAfter) })) : h('p', { class: 'muted' }, t('setup.access.certificate')),
      a.certificate ? null : h('div', {}, h('button', { type: 'button', class: 'linklike', onclick: () => wiz.goTo('done') }, t('setup.access.later'))));
  }
  async function saveAccess() {
    const a = state.access;
    if (!a.editable) return true;
    const v = names.getValues();
    if (!v.ok) return false;
    if (a.certificate && [...a.certificate.names].sort().join() === [...v.values.names].sort().join()) return true;
    try { state.access = await api.post('/operations/client-access/certificate', v.values); return true; } catch (e) { return throwRest(names, e); }
  }

  // ----- Fertig -----
  function done() {
    enter('done');
    const a = state.access;
    const go = (label, hash) => h('div', { class: 'row' }, button({ label, onClick: () => o.onDone(hash) }));
    const ready = a.certificate || a.addresses.length;
    const list = [
      !ready ? { key: 'access', body: go('setup.next.access.do', '#/verwaltung/system') } : a.restartRequired ? { key: 'restart', body: h('details', { class: 'help' }, h('summary', {}, t('setup.next.restart.how')), h('p', { class: 'muted small' }, 'Windows (PowerShell)'), h('pre', { class: 'code-block' }, 'Restart-Service ictbaden-vorrat'), h('p', { class: 'muted small' }, 'Linux'), h('pre', { class: 'code-block' }, 'sudo systemctl restart ictbaden-vorrat')) } : { key: 'open' },
      { key: 'connect', body: h('div', { class: 'row' }, button({ label: 'setup.next.connect.do', onClick: () => o.onDone('#/anbinden') }), a.authority ? button({ label: 'setup.next.authority', icon: 'download', onClick: () => download('/operations/client-access/authority').catch(toast) }) : null) },
      state.mode === 'offline' ? { key: 'import', body: go('setup.next.import.do', '#/uebergabe/einlesen') } : state.selection.configured ? { key: 'approve', body: go('setup.next.approve.do', '#/updates') } : { key: 'choose', body: go('setup.next.choose.do', '#/abgleich/auswahl') },
    ];
    return h('div', { class: 'stack' }, h('p', {}, t('setup.done.text')), a.certificate ? h('div', { class: 'stack' }, h('strong', {}, t('setup.access.address')), addressBox(addressFor(a.certificate.names))) : null,
      h('ol', { class: 'pack-steps next-steps' }, list.map((x, i) => h('li', {}, h('span', { class: 'pack-n', 'aria-hidden': 'true' }, String(i + 1)), h('div', {}, h('strong', {}, t('setup.next.' + x.key)), h('span', {}, t('setup.next.' + x.key + '.text')), x.body)))));
  }

  const productStep = { id: 'products', label: 'setup.step.products', render: products, next: saveProducts };
  const steps = [
    { id: 'use', label: 'setup.step.use', render: use, next: async () => { await setMode(state.mode); arrange(); } },
    { id: 'access', label: 'setup.step.access', render: accessStep, next: saveAccess },
    { id: 'done', label: 'setup.step.done', render: done },
  ];
  /** Ohne Internet kommen die Produkte mit dem Paket; der Schritt fällt weg. */
  function arrange() {
    const at = steps.indexOf(productStep);
    if (state.mode === 'online' && at < 0) steps.splice(1, 0, productStep);
    if (state.mode === 'offline' && at >= 0) steps.splice(at, 1);
  }
  arrange();
  const wiz = /** @type {any} */ (wizard({ steps, start: o.start, leave: stop, finishLabel: 'setup.finish', onFinish: async () => { o.onDone('#/uebersicht'); } }));
  wiz.stop = stop;
  return wiz;
}

/**
 * Setzt die Einrichtung nach dem Anlegen des Verwalters fort, noch ohne Seitenleiste.
 * @param {HTMLElement} root
 * @param {object} me der neue Verwalter
 * @returns {Promise<object>} dasselbe Konto mit seinen Vorlieben
 */
export async function continueSetup(root, me) {
  setMe(me);
  await remember('use');
  store.info = await api.get('/info');
  return new Promise((resolve) => {
    let step = 'use';
    let wiz = null;
    const finish = (hash) => { wiz?.stop(); off(); location.hash = hash; resolve(store.me); };
    async function draw() {
      wiz?.stop();
      document.title = t('ui.setup.title') + ' – ' + store.info.product;
      const box = h('div', { class: 'gate-steps' }, h('h1', { class: 'gate-title' }, t('setup.title', { name: store.me.displayName })), loading());
      gate(root, box, { wide: true });
      try {
        wiz = await assistant({ start: step, onDone: finish, onStep: (id) => { if (id !== step) remember(id); step = id; } });
        box.lastElementChild.replaceWith(wiz);
      } catch (e) { box.lastElementChild.replaceWith(errorNotice(e, draw), h('div', {}, button({ label: 'setup.skip', onClick: () => finish('#/uebersicht') }))); }
    }
    const off = onLangChange(draw);
    draw();
  });
}

export default {
  id: 'setup.next', route: '/erste-schritte', permission: 'operations.settings', narrow: true,
  async render(el, ctx) {
    const wiz = await assistant({ start: prefs.get(OPEN), signal: ctx.signal, onDone: (hash) => ctx.navigate(hash), onStep: (id) => { if (prefs.get(OPEN)) remember(id); } });
    ctx.onDispose(wiz.stop);
    ctx.title(t('setup.page'));
    el.append(pageHeader({ title: t('setup.page'), subtitle: t('setup.page.text') }), card({ body: wiz }));
  },
};

registerTile({
  id: 'setup.next', order: 1, size: 'wide', permission: 'operations.settings', visible: () => !!prefs.get(OPEN),
  render(el) {
    el.classList.add('tile-plain');
    replace(el, hero({ title: t('setup.tile.title'), sub: t('setup.tile.text'), actions: [{ label: 'setup.tile.go', kind: 'primary', icon: 'arrowRight', onClick: () => { location.hash = '#/erste-schritte'; } }, { label: 'setup.tile.done', kind: 'quiet', onClick: () => prefs.set(OPEN, null).then(() => el.remove()).catch(toast) }] }));
  },
});
registerCommand({ id: 'setup.next', order: 90, label: 'setup.page', icon: 'star', permission: 'operations.settings', href: '#/erste-schritte' });
