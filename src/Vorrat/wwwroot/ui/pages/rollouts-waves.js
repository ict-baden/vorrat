// SPDX-License-Identifier: MIT
// Wellen und Gruppen: Tafel mit vier Feldern. Gruppen lassen sich mit der Maus ziehen, mit den Pfeiltasten schieben oder über ihr Menü versetzen.

import { t, h, announce, api, can, confirm, debounce, errorNotice, fmt, icon, isAbort, live, loading, menu, notice, pageHeader, replace, seg, toast } from '../kit.js';
import { computersText, groupName } from './updates-common.js';
import { LANES, UNASSIGNED, isOpen, laneBeside, lanes, startedIn } from './rollouts-logic.js';
import { waveName } from './rollouts-plan.js';

const DRAG = 'application/x-vorrat-group';

export default {
  id: 'rollouts.waves', route: '/verteilung/wellen', nav: { section: 'rollouts', label: 'rollouts.nav.waves', icon: 'layers', order: 20, permission: 'computers.view' },
  render(el, ctx) {
    const board = h('div', {}, loading());
    const editable = can('computers.manage');
    let groups = [];
    let open = [];
    let moving = false;

    async function load(quiet = false) {
      const opts = { signal: ctx.signal, background: quiet };
      try {
        const [g, r] = await Promise.all([api.get('/computer-groups', opts), can('updates.view') ? api.get('/rollouts', { ...opts, query: { 'filter.state': 'running,paused', limit: 50 } }) : { items: [] }]);
        if (moving) return;
        const same = JSON.stringify([groups, open]) === JSON.stringify([g.items, r.items]);
        [groups, open] = [g.items, r.items];
        if (!quiet || !same) draw();
      } catch (e) { if (!isAbort(e) && !quiet) replace(board, errorNotice(e, () => load())); }
    }

    /** Versetzt eine Gruppe; läuft in der Zielwelle schon eine Verteilung, erst nach Rückfrage. */
    async function move(group, wave, undo = false) {
      if (moving || (group.wave ?? null) === wave) return;
      const affected = startedIn(open, wave);
      if (affected.length && !undo && !await confirm({ title: t('rollouts.board.nowTitle', { group: groupName(group) }), text: t(affected.some(r => r.state === 'running') ? 'rollouts.board.nowText' : 'rollouts.board.nowTextPaused', { rollouts: fmt.list(affected.map(r => r.name)), count: group.computers }), confirmLabel: 'rollouts.board.move' })) return;
      moving = true;
      const before = group.wave ?? null;
      try {
        const next = await api.put('/computer-groups/' + seg(group.id), { wave }, { version: group.version });
        groups = groups.map(g => (g.id === next.id ? next : g));
        draw(group.id);
        const text = t(wave ? 'rollouts.board.moved' : 'rollouts.board.movedOut', { group: groupName(group), wave: waveName(wave) });
        if (undo) announce(text); else toast(text, 'success', { action: { label: 'rollouts.board.undo', onClick: () => move(next, before, true) } });
      } catch (e) { if (!isAbort(e)) { toast(e); moving = false; load(true); } } finally { moving = false; }
    }

    function draw(focus) {
      const at = focus || (board.contains(document.activeElement) ? /** @type {HTMLElement} */ (document.activeElement).dataset.group : null);
      const map = lanes(groups);
      replace(board,
        open.some(isOpen) ? notice('info', t('rollouts.board.running', { count: open.length, names: fmt.list(open.map(r => r.name)) }), h('a', { class: 'btn btn-small', href: '#/verteilung' }, t('updates.show'))) : null,
        !LANES.some(l => l && map.get(l).length) ? notice('warning', t('approvals.noWaves')) : null,
        h('div', { class: 'board' }, LANES.map((wave, i) => lane(wave, i, map.get(wave)))),
        editable ? h('p', { class: 'muted small board-help' }, icon('keyboard', { size: 15 }), t('rollouts.board.keys')) : h('p', { class: 'muted small board-help' }, t('rollouts.board.readOnly')));
      if (at) /** @type {HTMLElement} */ (board.querySelector(`[data-group="${CSS.escape(at)}"]`))?.focus({ preventScroll: true });
    }

    function lane(wave, i, members) {
      const total = members.reduce((a, g) => a + g.computers, 0);
      const box = h('section', { class: ['lane', wave ? 'lane-wave' : 'lane-none'], 'aria-label': waveName(wave) },
        h('header', {}, wave ? h('span', { class: 'lane-n', 'aria-hidden': 'true' }, String(i)) : null, h('div', {}, h('h2', {}, waveName(wave)), h('p', { class: 'small muted' }, computersText(total)))),
        h('p', { class: 'lane-about small' }, t('rollouts.lane.' + (wave || 'none'))),
        h('ul', {}, members.map(g => h('li', {}, card(g))), !members.length ? h('li', { class: 'lane-empty muted small' }, t(editable ? 'rollouts.board.empty' : 'rollouts.board.emptyView')) : null));
      if (editable) {
        let depth = 0;
        box.addEventListener('dragenter', (e) => { if (e.dataTransfer.types.includes(DRAG)) { e.preventDefault(); depth++; box.classList.add('is-over'); } });
        box.addEventListener('dragover', (e) => { if (e.dataTransfer.types.includes(DRAG)) { e.preventDefault(); e.dataTransfer.dropEffect = 'move'; } });
        box.addEventListener('dragleave', (e) => { if (e.dataTransfer.types.includes(DRAG) && --depth <= 0) { depth = 0; box.classList.remove('is-over'); } });
        box.addEventListener('drop', (e) => {
          depth = 0;
          box.classList.remove('is-over');
          const group = groups.find(g => g.id === e.dataTransfer.getData(DRAG));
          if (group) { e.preventDefault(); move(group, wave); }
        });
      }
      return box;
    }

    function card(g) {
      const fixed = g.id === UNASSIGNED;
      const inner = [icon(fixed ? 'lock' : editable ? 'grip' : 'group', { size: 16 }), h('span', { class: 'group-text' }, h('strong', {}, groupName(g)), h('span', { class: 'small muted' }, fixed ? t('rollouts.board.fixed') : computersText(g.computers)))];
      if (!editable || fixed) return h('div', { class: 'group-card is-fixed' }, inner);
      const b = h('button', { type: 'button', class: 'group-card', draggable: 'true', dataset: { group: g.id }, 'aria-haspopup': 'menu', 'aria-label': t('rollouts.board.card', { group: groupName(g), computers: computersText(g.computers), wave: waveName(g.wave) }),
        onclick: () => menu(b, [{ heading: t('rollouts.board.moveTo') }, ...LANES.map(l => ({ text: waveName(l), checked: (g.wave ?? null) === l, onClick: () => move(g, l) }))]) }, inner);
      b.addEventListener('keydown', (e) => {
        const step = { ArrowLeft: -1, ArrowRight: 1 }[e.key];
        if (step) { e.preventDefault(); move(g, laneBeside(g.wave, step)); return; }
        const next = { ArrowUp: -1, ArrowDown: 1 }[e.key];
        if (!next) return;
        e.preventDefault();
        const cards = [...board.querySelectorAll('button.group-card')];
        /** @type {HTMLElement} */ (cards[cards.indexOf(b) + next])?.focus();
      });
      b.addEventListener('dragstart', (e) => { e.dataTransfer.setData(DRAG, g.id); e.dataTransfer.effectAllowed = 'move'; b.classList.add('is-dragged'); });
      b.addEventListener('dragend', () => b.classList.remove('is-dragged'));
      return b;
    }

    const later = debounce(() => load(true), 500);
    ctx.onDispose(live.on('computers', (x) => { if (x?.group) later(); }));
    ctx.onDispose(live.on('approvals', later));
    ctx.onDispose(() => later.cancel());
    el.append(pageHeader({ title: t('rollouts.nav.waves'), subtitle: t('rollouts.board.intro') }), board);
    load();
  },
};
