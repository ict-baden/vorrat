// SPDX-License-Identifier: MIT
// Assistent „Verteilung beginnen“: Updates wählen, Wellen prüfen, starten.

import { t, h, api, breadcrumb, can, emptyState, errorNotice, fmt, form, icon, isAbort, loading, pageHeader, replace, seg, toast, wizard } from '../kit.js';
import { needCount, quickOf } from './updates-logic.js';
import { groupName, plainTitle, severity, updateNames } from './updates-common.js';
import { sizeFacts } from './updates-decide.js';
import { WAVES, defaultPlan } from './rollouts-logic.js';
import { lastWaveStart, planControl, planError, planLine, waveName } from './rollouts-plan.js';

/** Vorschlag: was Rechner brauchen und worüber noch niemand entschieden hat. */
const SUGGESTED = { ...quickOf('needed').query(), 'filter.decision': 'undecided,detectOnly', sort: '-urgency', limit: 200 };

export default {
  id: 'rollouts.start', route: '/verteilung/neu', parent: 'rollouts', permission: 'updates.approve', narrow: true,
  render(el, ctx) {
    const body = h('div', {}, loading());
    el.append(breadcrumb([{ text: t('rollouts.nav.list'), href: '#/verteilung' }, { text: t('rollouts.start') }]), pageHeader({ title: t('rollouts.start'), subtitle: t('rollouts.start.intro') }), body);

    async function load() {
      try {
        const [list, groups, content] = await Promise.all([
          api.get('/updates', { query: SUGGESTED, signal: ctx.signal }).then(r => r.items),
          can('computers.view') ? api.get('/computer-groups', { signal: ctx.signal }).then(r => r.items) : [],
          api.get('/content', { signal: ctx.signal }).catch(e => { if (isAbort(e)) throw e; return null; })]);
        draw(list.filter(u => u.deployable), groups, content);
      } catch (e) { if (!isAbort(e)) replace(body, errorNotice(e, load)); }
    }

    function draw(items, groups, content) {
      const waves = groups.length ? WAVES.filter(w => groups.some(g => g.wave === w)) : WAVES;
      if (!waves.length) {
        replace(body, h('section', { class: 'card' }, emptyState({ icon: 'group', title: t('rollouts.start.noWaves'), text: t('rollouts.start.noWavesText'), actions: [{ label: 'rollouts.nav.waves', kind: 'primary', onClick: () => ctx.navigate('#/verteilung/wellen') }] })));
        return;
      }
      if (!items.length) {
        replace(body, h('section', { class: 'card' }, emptyState({ icon: 'success', title: t('rollouts.start.nothing'), text: t('rollouts.start.nothingText'), actions: [{ label: 'rollouts.start.toUpdates', kind: 'primary', onClick: () => ctx.navigate('#/updates') }] })));
        return;
      }
      // Sicherheitsupdates sind vorgewählt; Vorschauen und Kleineres entscheidet die Person
      const chosen = new Set(items.filter(u => u.severity && !u.beta).map(u => u.id));
      const picked = () => items.filter(u => chosen.has(u.id));
      let touched = false;
      let plan = defaultPlan();
      let name = t('updates.approve.nameDefault', { month: fmt.month(Date.now()) });
      let planForm = null;
      let nameForm = null;
      const eula = h('label', { class: 'check-row eula-row', hidden: true }, h('input', { type: 'checkbox', class: 'check' }), h('span', {}, t('updates.approve.eula')));
      ctx.guard(() => touched || !!planForm?.isDirty());

      const chooseStep = () => {
        const count = h('p', { class: 'start-count', role: 'status' });
        const recount = () => { count.textContent = t('rollouts.start.chosen', { count: chosen.size, size: fmt.bytes(picked().reduce((a, u) => a + u.size, 0)) }); };
        recount();
        return h('div', { class: 'stack' }, h('p', {}, t('rollouts.start.suggested')),
          h('ul', { class: 'start-list' }, items.map(u => h('li', {}, h('label', { class: 'start-item' },
            h('input', { type: 'checkbox', class: 'check', checked: chosen.has(u.id), onchange: (e) => { touched = true; if (e.currentTarget.checked) chosen.add(u.id); else chosen.delete(u.id); recount(); } }),
            h('span', { class: 'start-text' }, h('span', {}, plainTitle(u)), h('span', { class: 'small muted' }, [u.kb && 'KB' + u.kb, u.classification?.name, u.computers && t('updates.approve.needBy', { count: needCount(u.computers.counts) })].filter(Boolean).join(' · '))), severity(u.severity))))),
          count, h('p', { class: 'muted small' }, t('rollouts.start.others')));
      };
      const planStep = () => {
        planForm = form({ values: { plan }, fields: [{ name: 'plan', type: 'custom', label: 'updates.approve.plan', wide: true, control: planControl(groups), validate: planError }] });
        return h('div', { class: 'stack' }, h('p', {}, t('rollouts.start.planText')), planForm);
      };
      const checkStep = () => {
        nameForm = form({ values: { name }, fields: [{ name: 'name', type: 'text', label: 'updates.approve.name', help: 'updates.approve.nameHelp', maxLength: 200 }] });
        const first = groups.filter(g => g.wave === waves[0]);
        const fact = (ic, text) => h('li', {}, icon(ic, { size: 17 }), h('span', {}, text));
        return h('div', { class: 'stack' }, nameForm, updateNames(picked(), 6), h('p', {}, planLine(plan, waves)), eula,
          h('section', { class: 'facts-box' }, h('h3', {}, t('updates.whatHappens')), h('ul', { class: 'facts' },
            first.length ? fact('play', t('updates.approve.factFirst', { wave: waveName(waves[0]), groups: fmt.list(first.map(groupName)), count: first.reduce((a, g) => a + g.computers, 0) })) : null,
            waves.length > 1 ? fact('calendar', t(plan.waves.some(w => waves.slice(0, -1).includes(w.wave) && !w.automatic) ? 'updates.approve.factAsk' : 'updates.approve.factLater', { wave: waveName(waves.at(-1)), date: lastWaveStart(plan, waves) })) : null,
            fact('pause', t('rollouts.limits.failed', { count: plan.maxFailed })), sizeFacts(picked(), content))));
      };
      const wiz = wizard({
        finishLabel: 'updates.approve.startRollout',
        leave: () => { if (nameForm) name = nameForm.raw().name; if (planForm && !planError(planForm.raw().plan)) plan = planForm.raw().plan; },
        steps: [
          { id: 'updates', label: 'rollouts.start.stepUpdates', render: chooseStep, next: () => { if (chosen.size) return true; wiz.showError(t('rollouts.start.chooseOne')); return false; } },
          { id: 'plan', label: 'rollouts.start.stepPlan', render: planStep, next: () => { const v = planForm.getValues(); if (v.ok) plan = v.values.plan; return v.ok; } },
          { id: 'check', label: 'rollouts.start.stepCheck', render: checkStep, next: () => { const v = nameForm.getValues(); if (v.ok) name = v.values.name; return v.ok; } },
        ],
        onFinish: async () => {
          try {
            const r = await api.post('/rollouts', { name, updateIds: picked().map(u => u.id), plan, acceptEula: /** @type {HTMLInputElement} */ (eula.firstElementChild).checked });
            ctx.guard(() => false);
            toast(t('updates.approve.started', { name: r.name }), 'success');
            ctx.navigate('#/verteilung/' + seg(r.id));
          } catch (e) { if (e.key === 'approvals.eulaRequired') eula.hidden = false; throw e; }
        },
      });
      replace(body, h('section', { class: 'card' }, wiz));
    }
    load();
  },
};
