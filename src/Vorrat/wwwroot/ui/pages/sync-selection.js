// SPDX-License-Identifier: MIT
// Auswahl für den Abgleich: erst ein Vorschlag mit geläufigen Namen, dann alle Produkte als Baum, dann die Arten von Updates.

import { t, h, add, api, card, chip, emptyState, fmt, has, icon, isAbort, live, matchQuery, notice, pageHeader, registerSearch, replace, sameValue, saveBar, store, toast, uniqueId } from '../kit.js';
import { KINDS, PRODUCTS, filterTree, productTree, productsUnder, sortKinds, suggestedGroups } from './sync-model.js';
import { startSync } from './sync.js';

const GROUP_ICON = { client: 'monitor', server: 'layers', protection: 'shield' };

/** Geläufiger Name eines Produkts, sonst der von Microsoft. */
export const productName = (p) => (PRODUCTS[p.id] ? t('sync.product.' + PRODUCTS[p.id].text) : p.name);

/** Karte zum Ankreuzen mit Name und Erklärung. */
function pickCard(item, title, text, set, changed) {
  const box = h('input', { type: 'checkbox', class: 'check', checked: set.has(item.id), dataset: { pick: item.id }, onchange: (e) => { if (e.target.checked) set.add(item.id); else set.delete(item.id); changed(); } });
  return h('label', { class: 'pick-card' }, box, h('span', { class: 'pick-text' }, h('strong', {}, title), text ? h('span', {}, text) : null));
}

/** Hält alle Kästchen eines Bereichs auf dem Stand der Auswahl; dasselbe Produkt kann oben und im Baum stehen. */
function syncBoxes(root, set) {
  for (const box of /** @type {NodeListOf<HTMLInputElement>} */ (root.querySelectorAll('input[data-pick]'))) box.checked = set.has(box.dataset.pick);
}

/**
 * Vorgeschlagene Produkte nach Rechnern, Servern und Virenschutz.
 * @param {object[]} products
 * @param {Set<string>} set ausgewählte Kennungen, wird verändert
 * @param {() => void} changed
 */
export function suggestions(products, set, changed) {
  return h('div', {}, suggestedGroups(products).map(({ group, items }) => h('section', { class: 'pick-group' }, h('h3', {}, icon(GROUP_ICON[group], { size: 16 }), t('sync.group.' + group)),
    h('div', { class: 'pick-cards' }, items.map((p) => {
      const key = PRODUCTS[p.id]?.text;
      const name = productName(p);
      return pickCard(p, name, key && has('sync.product.' + key + '.help') ? t('sync.product.' + key + '.help') : name !== p.name ? t('sync.product.official', { name: p.name }) : null, set, changed);
    })))));
}

/**
 * Arten von Updates, jede mit einem Satz.
 * @param {object[]} kinds
 * @param {Set<string>} set
 * @param {() => void} changed
 */
export const kindList = (kinds, set, changed) => h('div', { class: 'kind-list' }, sortKinds(kinds).map(k => pickCard(k, k.name, KINDS[k.id] ? t('sync.kind.' + KINDS[k.id]) : null, set, changed)));

/** Baum aller Produkte mit Suche. update() übernimmt Änderungen, die anderswo entstanden. */
function productPicker(products, set, changed) {
  const tree = productTree(products);
  const open = new Set();
  const uid = uniqueId('ptree');
  const box = h('div', { class: 'ptree-box' });
  const count = h('span', { class: 'tbl-count', role: 'status' });
  const search = /** @type {HTMLInputElement} */ (h('input', { type: 'search', class: 'input', placeholder: t('sync.products.search'), 'aria-label': t('sync.products.search'), oninput: () => draw() }));
  // was ausgewählt ist, soll man sehen, ohne zu suchen
  const reveal = (nodes) => nodes.some((n) => { const inside = reveal(n.children); if (inside) open.add(n.item.id); return inside || set.has(n.item.id); });
  reveal(tree);

  function row(node, searching) {
    const { item, children } = node;
    const all = productsUnder(node);
    const id = uid + item.id;
    const shown = children.length > 0 && (searching || open.has(item.id));
    const label = productName(item);
    const input = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', dataset: children.length ? { folder: item.id } : { pick: item.id }, onchange: () => {
      for (const p of all) if (input.checked) set.add(p.id); else set.delete(p.id);
      changed();
    } }));
    const kids = h('ul', { id, hidden: !shown }, shown ? children.map(c => row(c, searching)) : null);
    const toggle = children.length ? h('button', { type: 'button', class: 'ptree-open', 'aria-expanded': String(shown), 'aria-controls': id, 'aria-label': t('sync.products.open', { name: label }), onclick: () => {
      const now = kids.hidden;
      if (now) open.add(item.id); else open.delete(item.id);
      if (now && !kids.childElementCount) add(kids, children.map(c => row(c, searching)));
      kids.hidden = !now;
      toggle.setAttribute('aria-expanded', String(now));
      update();
    } }, icon('chevronRight', { size: 15 })) : h('span', { class: 'ptree-gap' });
    const li = h('li', { class: children.length ? 'ptree-folder' : undefined }, h('div', { class: 'ptree-row' }, toggle, h('label', {}, input, h('span', { class: 'ptree-name' }, label, label !== item.name ? h('small', {}, item.name) : null)),
      children.length ? h('span', { class: 'ptree-count' }) : item.updates ? h('span', { class: 'ptree-count' }, t('sync.products.updates', { count: item.updates })) : null), kids);
    /** @type {any} */ (li).products = all;
    return li;
  }
  function update() {
    syncBoxes(box, set);
    for (const input of /** @type {NodeListOf<HTMLInputElement>} */ (box.querySelectorAll('input[data-folder]'))) {
      const li = /** @type {any} */ (input.closest('li'));
      const on = li.products.filter(p => set.has(p.id)).length;
      input.checked = on === li.products.length;
      input.indeterminate = on > 0 && on < li.products.length;
      li.querySelector('.ptree-count').textContent = t('sync.products.of', { count: on, total: li.products.length });
    }
  }
  function draw() {
    const q = search.value.trim();
    const nodes = filterTree(tree, q, productName);
    const hits = nodes.flatMap(productsUnder).length;
    count.textContent = q ? t('sync.products.hits', { count: hits }) : t('sync.products.total', { count: hits });
    replace(box, nodes.length ? h('ul', { class: 'ptree', 'aria-label': t('sync.products.all') }, nodes.map(n => row(n, !!q))) : h('p', { class: 'list-none muted' }, t('sync.products.none', { query: q })));
    update();
  }
  draw();
  const el = /** @type {any} */ (h('div', { class: 'stack' }, h('div', { class: 'tbl-bar' }, h('div', { class: 'search-box' }, icon('search', { size: 15 }), search), count), box));
  el.update = update;
  el.search = (text) => { search.value = text; draw(); };
  return el;
}

export default {
  id: 'sync.selection', route: '/abgleich/auswahl', nav: { section: 'sync', label: 'sync.nav.selection', icon: 'select', order: 20, permission: 'sync.manage' },
  async render(el, ctx) {
    let data = await api.get('/sync/selection', { signal: ctx.signal });
    el.append(pageHeader({ title: t('sync.nav.selection'), subtitle: t('sync.selection.intro') }));
    if (!data.products.length) {
      el.append(card({ body: emptyState({ icon: 'download', title: t('sync.catalog.title'), text: t(store.info.demo ? 'sync.demo.note' : 'sync.catalog.text'), actions: [{ label: 'sync.catalog.load', icon: 'refresh', kind: 'primary', onClick: async () => { if (await startSync('categories')) ctx.navigate('#/abgleich'); } }, { label: 'sync.catalog.later', href: '#/abgleich', onClick: () => ctx.navigate('#/abgleich') }] }) }));
      return;
    }
    const products = new Set();
    const kinds = new Set();
    let saved = null;
    const now = () => ({ products: [...products].sort(), classifications: [...kinds].sort() });
    function take(next, keep = false) {
      // eigene Änderungen auf den neuen Stand übertragen: was ich hinzufügte und wegnahm
      const mine = keep ? now() : null;
      const base = saved;
      data = next;
      for (const [set, list, key] of /** @type {const} */ ([[products, data.products, 'products'], [kinds, data.classifications, 'classifications']])) {
        set.clear();
        for (const x of list) if (x.selected) set.add(x.id);
        if (!mine) continue;
        for (const id of mine[key]) if (!base[key].includes(id)) set.add(id);
        for (const id of base[key]) if (!mine[key].includes(id)) set.delete(id);
      }
      saved = { products: data.products.filter(x => x.selected).map(x => x.id).sort(), classifications: data.classifications.filter(x => x.selected).map(x => x.id).sort() };
    }
    take(data);
    const after = h('div');
    const summary = h('div', { class: 'pick-sum' });
    const suggested = h('div');
    const kindBox = h('div');
    let picker = null;
    function changed() {
      syncBoxes(suggested, products);
      syncBoxes(kindBox, kinds);
      picker?.update();
      replace(summary, h('strong', {}, t('sync.selection.count', { products: products.size, kinds: kinds.size })),
        h('span', { class: 'chips' }, data.products.filter(p => products.has(p.id)).slice(0, 8).map(p => chip(productName(p))), products.size > 8 ? chip('+' + fmt.integer(products.size - 8)) : null));
      bar.update();
    }
    const bar = saveBar({
      ctx, isDirty: () => !sameValue(now(), saved), onReset: () => { take(data); changed(); },
      onReload: async (keep) => { take(await api.get('/sync/selection', { signal: ctx.signal }), keep); changed(); },
      onSave: async () => {
        const before = saved;
        const next = await api.put('/sync/selection', now(), { version: data.version });
        take(next);
        changed();
        const fresh = [...saved.products, ...saved.classifications].filter(id => ![...before.products, ...before.classifications].includes(id)).length;
        replace(after, !data.configured ? notice('warning', t(products.size ? 'sync.saved.noKinds' : 'sync.saved.noProducts'))
          : notice('success', t(fresh ? 'sync.saved.fresh' : 'sync.saved.less'), fresh ? { label: 'sync.now', icon: 'refresh', onClick: async () => { await startSync(); ctx.navigate('#/abgleich'); } } : null));
        after.scrollIntoView({ block: 'nearest' });
        toast(t('ui.common.saved'), 'success');
      },
    });
    picker = productPicker(data.products, products, changed);
    replace(suggested, suggestions(data.products, products, changed));
    replace(kindBox, kindList(data.classifications, kinds, changed));
    if (ctx.query.q) picker.search(ctx.query.q);
    const all = h('details', { class: 'more-fields', open: !!ctx.query.q }, h('summary', {}, t('sync.products.all')), picker);
    el.append(after, card({ body: summary }),
      card({ title: t('sync.products.title'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('sync.products.text')), suggested, all) }),
      card({ title: t('sync.kinds.title'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('sync.kinds.text')), kindBox) }), bar);
    changed();
    ctx.onDispose(live.on('sync', async (d) => {
      if (d?.selection == null || d.selection === data.version) return;
      try {
        const next = await api.get('/sync/selection', { signal: ctx.signal, background: true });
        if (next.version === data.version) return;
        if (bar.isDirty()) bar.outdated(); else { take(next); changed(); }
      } catch (e) { if (!isAbort(e)) console.warn(e); }
    }));
  },
};

registerSearch({
  id: 'sync.products', order: 65, label: 'sync.nav.selection', icon: 'select', permission: 'sync.manage',
  search: async (q, signal) => (await api.get('/sync/selection', { signal, background: true })).products.filter(p => p.kind === 'product' && matchQuery(p.name + ' ' + productName(p), q)).slice(0, 5)
    .map(p => ({ title: productName(p), sub: t(p.selected ? 'sync.search.on' : 'sync.search.off'), href: '#/abgleich/auswahl?q=' + encodeURIComponent(p.name) })),
});
