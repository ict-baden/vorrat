// SPDX-License-Identifier: MIT
// Automatische Regeln: Liste als Sätze, Bearbeiten mit Vorschau „würde heute diese Updates treffen“.

import { t, h, api, breadcrumb, can, card, chip, confirm, debounce, emptyState, errorNotice, errorText, fmt, form, icon, isAbort, keepFocus, live, loading, notice, pageHeader, replace, saveBar, seg, spinner, toast } from '../kit.js';
import { SEVERITIES } from './updates-logic.js';
import { groupName, plainTitle, severity } from './updates-common.js';
import { UNASSIGNED, defaultPlan } from './rollouts-logic.js';
import { planControl, planError, planLine } from './rollouts-plan.js';
import { conditions, definitionOf, emptyRule, isTooWide, valuesOf } from './rules-text.js';

const severityName = (s) => t(s === 'none' ? 'updates.severityNone' : 'reports.severity.' + s);
const EFFECT = { applies: 'good', alreadyDecided: undefined, inRollout: 'accent', eulaRequired: 'warning' };

/** Produkte und Arten mit Namen, einmal je Seite. */
async function loadNames(signal) {
  const c = await api.get('/catalog/categories', { signal });
  return { ...c, names: new Map([...c.classifications, ...c.products].map(x => [x.id.toLowerCase(), x.name])) };
}

/** Regel in Worten: links wen sie trifft, rechts was geschieht. */
function sentence(rule, names, groups) {
  const c = conditions(rule.definition, names);
  const words = (list) => fmt.list(list.map(x => x ?? t('rules.gone')), 'disjunction');
  const when = [c.kinds.length && words(c.kinds), c.products.length && t(c.kinds.length ? 'rules.for' : 'rules.anyFor', { products: words(c.products) }), c.severities.length && t('rules.withSeverity', { severities: words(c.severities.map(severityName)) })].filter(Boolean).join(' ');
  const d = rule.definition;
  const then = d.action === 'rollout' ? planLine(d.rollout || defaultPlan()) : d.allGroups ? t('rules.then.all') : t('rules.then.groups', { groups: fmt.list(d.groupIds.map(id => { const g = groups.find(x => x.id === id); return g ? groupName(g) : t('rules.gone'); })) });
  return h('div', { class: 'rule-flow' }, h('div', { class: 'rule-when' }, h('span', { class: 'rule-label' }, t('rules.when')), h('span', {}, when)), icon('arrowRight', { size: 20, className: 'rule-arrow' }), h('div', { class: 'rule-then' }, h('span', { class: 'rule-label' }, t('rules.then')), h('span', {}, then)));
}

const optionalGroups = (signal) => (can('computers.view') ? api.get('/computer-groups', { signal }).then(r => r.items) : Promise.resolve([]));

const list = {
  id: 'rules', route: '/verteilung/regeln', nav: { section: 'rollouts', label: 'rules.nav', icon: 'filter', order: 30, permission: 'updates.view' },
  render(el, ctx) {
    const body = h('div', {}, loading());
    const mayEdit = can('updates.approve');
    const create = mayEdit ? [{ label: 'rules.create', icon: 'plus', kind: 'primary', focus: 'create', onClick: () => ctx.navigate('#/verteilung/regeln/neu') }] : [];
    let known = null;
    async function load(quiet = false) {
      try {
        known ??= await Promise.all([loadNames(ctx.signal), optionalGroups(ctx.signal)]);
        const rules = (await api.get('/approval-rules', { signal: ctx.signal, background: quiet })).items;
        keepFocus(body, () => draw(rules));
      } catch (e) { if (!isAbort(e) && !quiet) replace(body, errorNotice(e, () => load())); }
    }
    async function toggle(rule, box) {
      const enabled = box.checked;
      try {
        await api.put('/approval-rules/' + seg(rule.id), { name: rule.name, enabled, definition: rule.definition }, { version: rule.version });
        toast(t(enabled ? 'rules.on' : 'rules.off', { name: rule.name }), 'success');
      } catch (e) { box.checked = !enabled; if (!isAbort(e)) toast(e); }
      load(true);
    }
    function draw(rules) {
      if (!rules.length) {
        replace(body, h('section', { class: 'card' }, emptyState({ icon: 'filter', title: t('rules.none.title'), text: t('rules.none.text'), actions: create.map(c => ({ ...c, focus: 'create2' })) })));
        return;
      }
      const [{ names }, groups] = known;
      replace(body, h('ul', { class: 'rules' }, rules.map(r => {
        const box = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'switch', role: 'switch', checked: r.enabled, disabled: !mayEdit, dataset: { focus: 'rule:' + r.id }, 'aria-label': t('rules.switch', { name: r.name }) }));
        box.addEventListener('change', () => toggle(r, box));
        return h('li', { class: ['card rule', !r.enabled && 'is-off'] },
          h('header', {}, h('h2', {}, h('a', { href: '#/verteilung/regeln/' + seg(r.id) }, r.name)), h('label', { class: 'rule-switch' }, h('span', { class: 'small muted', 'aria-hidden': 'true' }, t(r.enabled ? 'rules.isOn' : 'rules.isOff')), box)),
          sentence(r, names, groups),
          h('p', { class: 'small muted' }, r.decided ? t('rules.decided', { count: r.decided }) : t('rules.decidedNone')));
      })));
    }
    const later = debounce(() => load(true), 500);
    ctx.onDispose(live.on('approvals', (x) => { if (x?.rule) later(); }));
    ctx.onDispose(() => later.cancel());
    el.append(pageHeader({ title: t('rules.nav'), subtitle: t('rules.intro'), actions: create }), body);
    load();
  },
};

const edit = {
  id: 'rules.edit', route: '/verteilung/regeln/:id', parent: 'rules', permission: 'updates.view',
  render(el, ctx) {
    const isNew = ctx.params.id === 'neu';
    const mayEdit = can('updates.approve');
    const body = h('div', {}, loading());
    el.append(body);
    let rule = null;

    async function load() {
      try {
        const [catalog, groups, found] = await Promise.all([loadNames(ctx.signal), optionalGroups(ctx.signal), isNew ? { name: '', enabled: true, definition: emptyRule() } : api.get('/approval-rules/' + seg(ctx.params.id), { signal: ctx.signal })]);
        rule = found;
        draw(catalog, groups);
      } catch (e) {
        if (isAbort(e)) return;
        if (e.status === 404) ctx.missing(); else replace(body, errorNotice(e, load));
      }
    }

    function draw(catalog, groups) {
      // zur Wahl steht, wozu es Updates gibt; was die Regel schon nennt, bleibt stehen
      const choices = (items, kind) => items.filter(c => c.kind === kind && c.updates > 0).sort((a, b) => a.name.localeCompare(b.name)).map(c => ({ value: c.id, text: c.name, helpText: undefined }));
      const textOf = (id) => catalog.names.get(id.toLowerCase()) ?? t('rules.gone');
      const f = form({
        columns: 2, disabled: !mayEdit, values: valuesOf(rule), onChange: () => { bar?.update(); later(); },
        fields: [
          { name: 'name', type: 'text', label: 'rules.field.name', maxLength: 200, wide: true, placeholder: 'rules.field.namePlaceholder' },
          { type: 'heading', label: 'rules.head.when', help: 'rules.head.whenHelp' },
          { name: 'classifications', type: 'multi', label: 'updates.filter.kind', optional: true, hideOptional: true, scroll: true, options: choices(catalog.classifications, 'classification'), textOf },
          { name: 'products', type: 'multi', label: 'updates.filter.product', optional: true, hideOptional: true, scroll: true, options: choices(catalog.products, 'product'), textOf },
          { name: 'severities', type: 'multi', label: 'reports.column.severity', optional: true, hideOptional: true, wide: true, options: [...SEVERITIES, 'none'].map(s => ({ value: s, text: severityName(s) })) },
          { type: 'heading', label: 'rules.head.then' },
          { name: 'action', type: 'radio', cards: true, label: 'updates.approve.way', wide: true, options: [
            { value: 'rollout', label: 'updates.approve.waves', help: 'rules.action.rolloutHelp', icon: 'rollout' }, { value: 'all', label: 'rules.action.all', help: 'rules.action.allHelp', icon: 'check' }, { value: 'groups', label: 'rules.action.groups', help: 'rules.action.groupsHelp', icon: 'group' }] },
          { name: 'groupIds', type: 'multi', label: 'updates.approve.groups', wide: true, visibleIf: v => v.action === 'groups', options: groups.filter(g => g.id !== UNASSIGNED || rule.definition.groupIds.includes(g.id)).map(g => ({ value: g.id, text: groupName(g) })), textOf: () => t('rules.gone') },
          { name: 'deadlineDays', type: 'int', label: 'rules.field.deadline', help: 'rules.field.deadlineHelp', optional: true, min: 0, max: 365, visibleIf: v => v.action !== 'rollout' },
          { name: 'plan', type: 'custom', label: 'updates.approve.plan', wide: true, visibleIf: v => v.action === 'rollout', control: planControl(groups), validate: planError },
          { name: 'enabled', type: 'bool', label: 'rules.field.enabled', help: 'rules.field.enabledHelp', wide: true },
        ],
      });
      const preview = h('div', { class: 'rule-preview', 'aria-live': 'polite' });
      let last = null;
      let call = null;
      async function look() {
        call?.abort();
        call = new AbortController();
        const { signal } = call;
        const def = definitionOf(f.raw());
        if (def.action === 'approve' && !def.allGroups && !def.groupIds.length) def.allGroups = true; // für die Vorschau zählt nur, wen die Regel trifft
        if (def.rollout && planError(def.rollout)) def.rollout = null;
        if (def.deadlineDays != null) def.deadlineDays = null;
        if (isTooWide(def)) { last = null; replace(preview, h('p', { class: 'muted' }, t('rules.preview.choose'))); return; }
        if (!last) replace(preview, loading()); else preview.prepend(spinner({ small: true }));
        try {
          last = await api.post('/approval-rules/preview', def, { signal, background: true });
          if (!signal.aborted) show(last);
        } catch (e) { if (!isAbort(e)) replace(preview, h('p', { class: 'muted' }, errorText(e))); }
      }
      function show(p) {
        replace(preview, h('p', { class: 'rule-preview-count' }, h('strong', {}, fmt.integer(p.total)), h('span', {}, t('rules.preview.count', { count: p.total }))),
          p.total ? h('p', { class: 'small muted' }, t('rules.preview.applies', { count: p.applies })) : h('p', { class: 'muted' }, t('rules.preview.none')),
          h('ul', { class: 'rule-hits' }, p.items.slice(0, 12).map(u => h('li', {}, h('a', { href: '#/updates/' + seg(u.id) }, plainTitle(u)), h('span', { class: 'chips' }, severity(u.severity), chip(t('rules.effect.' + u.effect), { tone: EFFECT[u.effect], title: u.replacedBy?.map(r => r.title || r.kb).filter(Boolean).join(', ') || undefined }))))),
          p.total > 12 ? h('p', { class: 'small muted' }, t('updates.andMore', { count: p.total - 12 })) : null);
      }
      const later = debounce(look, 350);
      ctx.onDispose(() => { later.cancel(); call?.abort(); });

      const save = async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        const definition = definitionOf(v.values);
        if (isTooWide(definition)) { f.setError('classifications', t('approvals.ruleTooWide')); f.input('classifications')?.querySelector('input')?.focus(); return false; }
        const sent = f.raw();
        const data = { name: v.values.name, enabled: v.values.enabled, definition };
        try {
          const next = isNew ? await api.post('/approval-rules', data) : await api.put('/approval-rules/' + seg(rule.id), data, { version: rule.version });
          toast(t('ui.common.saved'), 'success');
          if (isNew) { ctx.guard(() => false); ctx.navigate('#/verteilung/regeln/' + seg(next.id)); return true; }
          rule = next;
          f.settle(sent);
          f.rebase(valuesOf(rule));
          return true;
        } catch (e) { f.setErrors(e); throw e; }
      };
      const bar = mayEdit ? saveBar({ ctx, isDirty: () => f.isDirty(), onSave: save, onReset: () => { f.reset(); look(); }, onReload: isNew ? undefined : async (keep) => { rule = await api.get('/approval-rules/' + seg(rule.id), { signal: ctx.signal }); if (keep) f.rebase(valuesOf(rule)); else f.markSaved(valuesOf(rule)); look(); } }) : null;

      async function run() {
        if (f.isDirty()) { toast(t('rules.run.saveFirst'), 'warning'); return; }
        const n = last?.applies ?? 0;
        if (!n) { toast(t('rules.run.nothing')); return; }
        if (!await confirm({ title: t('rules.run.title'), text: t(rule.definition.action === 'rollout' ? 'rules.run.textRollout' : 'rules.run.textApprove', { count: n }), confirmLabel: 'rules.run' })) return;
        try { const r = await api.post(`/approval-rules/${seg(rule.id)}/run`); toast(t('rules.run.done', { count: r.updates }), 'success'); look(); } catch (e) { if (!isAbort(e)) toast(e); }
      }
      async function remove() {
        if (!await confirm({ title: t('rules.delete.title', { name: rule.name }), text: t('rules.delete.text'), confirmLabel: 'ui.common.delete', danger: true })) return;
        try { await api.del('/approval-rules/' + seg(rule.id), { version: rule.version }); ctx.guard(() => false); toast(t('rules.deleted'), 'success'); ctx.navigate('#/verteilung/regeln'); } catch (e) { if (!isAbort(e)) toast(e); }
      }
      const name = isNew ? t('rules.create') : rule.name;
      ctx.title(name);
      replace(body, breadcrumb([{ text: t('rules.nav'), href: '#/verteilung/regeln' }, { text: name }]),
        pageHeader({ title: name, subtitle: t(isNew ? 'rules.createText' : 'rules.editText'), actions: isNew || !mayEdit ? [] : [{ label: 'rules.run', icon: 'play', onClick: run }, { label: 'ui.common.delete', icon: 'trash', kind: 'ghost-danger', onClick: remove }] }),
        mayEdit ? null : notice('info', t('rules.readOnly')),
        h('div', { class: 'with-aside aside-wide rule-edit' }, h('div', { class: 'stack' }, h('section', { class: 'card' }, f), bar), h('div', { class: 'aside-sticky' }, card({ title: t('rules.preview.title'), body: preview }))));
      look();
      if (isNew) f.focusFirst();
    }
    load();
  },
};

export default [list, edit];
