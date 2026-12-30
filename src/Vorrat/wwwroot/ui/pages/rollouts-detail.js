// SPDX-License-Identifier: MIT
// Eine Verteilung: Weg, Stand, Aktionen, enthaltene Updates, Verlauf.

import { t, h, api, breadcrumb, can, card, debounce, errorNotice, fmt, has, icon, isAbort, keepFocus, live, loading, replace, seg, statusDot } from '../kit.js';
import { computersText, plainTitle } from './updates-common.js';
import { isOpen } from './rollouts-logic.js';
import { rolloutPath } from './rollouts-path.js';
import { waveName } from './rollouts-plan.js';
import { actionButton, stopPanel } from './rollouts-stop.js';

const EVENT = { started: 'busy', waveStarted: 'busy', finished: 'good', resumed: 'busy', paused: 'warning', pausedFailed: 'critical', stalled: 'critical', restored: 'warning', cancelled: 'off', updatesRemoved: 'off' };
const FILES = { ready: 'good', loading: 'busy', queued: 'busy', failed: 'critical', missing: 'unknown' };

/** Der Satz unter dem Namen: wo sie gerade steht. */
function headline(r) {
  const wave = r.waves.find(w => w.wave === r.wave);
  if (r.state === 'finished') return t('rollouts.head.finished', { date: fmt.date(r.finishedAt) });
  if (r.state === 'cancelled') return t('rollouts.head.cancelled', { date: fmt.date(r.finishedAt) });
  const c = wave?.computers;
  return t(r.state === 'paused' ? 'rollouts.head.paused' : 'rollouts.head.running', { wave: waveName(r.wave) }) + (c?.relevant ? ' ' + t('rollouts.head.progress', { installed: c.installed, count: c.relevant }) : '');
}

export default {
  id: 'rollouts.detail', route: '/verteilung/:id', parent: 'rollouts', permission: 'updates.view',
  render(el, ctx) {
    const id = ctx.params.id;
    const body = h('div', {}, loading());
    let shown = '';
    let running = false;
    async function load(quiet = false) {
      try {
        const r = await api.get('/rollouts/' + seg(id), { signal: ctx.signal, background: quiet });
        const seen = JSON.stringify(r);
        if (!quiet || seen !== shown) { shown = seen; keepFocus(body, () => draw(r)); }
      } catch (e) {
        if (isAbort(e)) return;
        if (e.status === 404) ctx.missing(); else if (!quiet) replace(body, errorNotice(e, () => load()));
      }
    }
    function draw(r) {
      ctx.title(r.name);
      const done = () => load(true);
      running = r.state === 'running';
      replace(body, breadcrumb([{ text: t('rollouts.nav.list'), href: ctx.listHref('/verteilung') }, { text: r.name }]),
        h('header', { class: 'rollout-head' }, h('div', {}, h('h1', {}, r.name), h('p', { class: 'rollout-lead' }, headline(r)), h('p', { class: 'muted' }, t('rollouts.about', { count: r.updates, date: fmt.date(r.createdAt), name: r.createdBy?.name || 'Vorrat' }))),
          running && can('updates.approve') ? h('div', { class: 'page-actions' }, actionButton(r, 'next', done), actionButton(r, 'pause', done), actionButton(r, 'cancel', done, { kind: 'ghost-danger' })) : null),
        h('section', { class: ['card rollout-path-card', r.state === 'paused' && 'is-stopped'] }, rolloutPath(r)),
        r.state === 'paused' ? stopPanel(r, ctx, done) : null,
        h('div', { class: 'with-aside aside-wide rollout-columns' },
          h('div', { class: 'stack' },
            card({ title: t('rollouts.updates', { count: r.updateList.length }), body: r.updateList.length ? h('ul', { class: 'rollout-updates' }, r.updateList.map(u => h('li', {}, icon('updates', { size: 17 }), h('a', { href: '#/updates/' + seg(u.id) }, plainTitle(u)), h('span', { class: 'muted small' }, u.kb ? 'KB' + u.kb : ''),
              u.content && isOpen(r) ? statusDot(FILES[u.content] || 'unknown', t('updates.files.' + u.content)) : null))) : h('p', { class: 'muted' }, t('rollouts.updatesNone')) }),
            card({ title: t('rollouts.limits.title'), body: h('ul', { class: 'facts' },
              h('li', {}, icon('chart', { size: 17 }), h('span', {}, t('rollouts.limits.percent', { percent: r.minInstalledPercent }))),
              h('li', {}, icon('pause', { size: 17 }), h('span', {}, t('rollouts.limits.failed', { count: r.maxFailed }))),
              h('li', {}, icon('clock', { size: 17 }), h('span', {}, r.deadlineDays == null ? t('rollouts.limits.noDeadline') : t('rollouts.limits.deadline', { count: r.deadlineDays }))),
              notConcerned(r)) })),
          h('div', { class: 'aside-cards' }, card({ title: t('rollouts.history'), body: h('ul', { class: 'timeline' }, r.events.map(e => h('li', {},
            h('span', { class: ['dot', 'dot-' + (EVENT[e.type] || 'unknown')], 'aria-hidden': 'true' }),
            h('div', {}, h('strong', {}, e.type === 'waveStarted' && e.wave ? t('rollouts.waveBegan', { wave: waveName(e.wave) }) : has('approvals.rollout.event.' + e.type) ? t('approvals.rollout.event.' + e.type, e.args) : e.type), h('p', { class: 'small muted' }, e.actor?.kind === 'system' ? t('rollouts.byItself') : e.actor?.name)),
            h('time', { class: 'timeline-when small muted', datetime: e.at }, fmt.dateTimeShort(e.at))))) }))));
    }
    /** Rechner, zu denen nichts passt: Sie fehlen im Weg, und jemand könnte sie vermissen. */
    function notConcerned(r) {
      const none = r.waves.reduce((a, w) => a + (w.computers?.notApplicable || 0), 0);
      return none ? h('li', {}, icon('info', { size: 17 }), h('span', {}, t('rollouts.limits.notConcerned', { computers: computersText(none) }))) : null;
    }
    const later = debounce(() => load(true), 500);
    ctx.onDispose(live.on('approvals', (x) => { if (!x?.rollout || x.rollout === id) later(); }));
    ctx.onDispose(live.on('computers', later));
    ctx.onDispose(() => later.cancel());
    // die Restzeit läuft mit
    const tick = setInterval(() => { if (running) { shown = ''; load(true); } }, 60_000);
    ctx.onDispose(() => clearInterval(tick));
    el.append(body);
    load();
  },
};
