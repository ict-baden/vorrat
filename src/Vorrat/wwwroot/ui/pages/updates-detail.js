// SPDX-License-Identifier: MIT
// Einzelansicht eines Updates: worum es geht, wer es braucht, was entschieden wurde, Dateien, was es ersetzt.

import { t, h, add, api, ago, breadcrumb, button, can, card, chip, emptyState, errorNotice, fmt, icon, isAbort, keepFocus, live, loading, notice, replace, seg, statusDot, debounce } from '../kit.js';
import { articleUrl, isKnown, needCount, newestOf, parts } from './updates-logic.js';
import { computersText, copyLine, decision, groupName, legend, plainTitle, segments, severity, shortName } from './updates-common.js';
import { failedList, loadFailed } from './updates-failed.js';
import { approve, decline, reset } from './updates-decide.js';
import { isOpen } from './rollouts-logic.js';

const PART_NAME = { installed: 'updates.part.installed', open: 'updates.part.open', failed: 'updates.part.failed', unknown: 'updates.part.unknown' };
const named = (counts) => parts(counts).map(p => ({ ...p, name: t(PART_NAME[p.id]), text: t('updates.partText.' + p.id, { count: p.value }) }));

/** Der Satz ganz oben: Wer braucht es, wer hat es schon? */
function answer(u) {
  const c = u.computers?.counts;
  if (!c) return null;
  const need = needCount(c);
  if (!isKnown(c)) return t('updates.answer.unknown');
  if (!need) return c.installed ? t('updates.answer.done', { count: c.installed }) : t('updates.answer.none');
  return c.installed ? t('updates.answer.some', { count: need, installed: c.installed }) : t('updates.answer.need', { count: need });
}

function relation(refs, max = 5) {
  return h('ul', { class: 'upd-links' }, refs.slice(0, max).map(r => h('li', {}, icon('updates', { size: 15 }), h('a', { href: '#/updates/' + seg(r.id) }, r.title || shortName(r)))),
    refs.length > max ? h('li', { class: 'muted' }, t('updates.andMore', { count: refs.length - max })) : null);
}

/** Stand und Entscheidung je Gruppe. */
function groupTable(u) {
  const counts = new Map((u.computers?.groups || []).map(g => [g.groupId, g.counts]));
  const groups = u.approvals?.groups || u.computers?.groups || [];
  if (!groups.length) return h('p', { class: 'muted' }, t('updates.groups.none'));
  return h('ul', { class: 'upd-groups' }, groups.map(g => {
    const c = counts.get(g.groupId);
    const shown = named(c).filter(p => p.id !== 'unknown' || !isKnown(c));
    const done = c && needCount(c) === 0 && c.installed > 0;
    return h('li', {}, h('div', { class: 'upd-group-head' }, h('strong', {}, groupName(g)),
      u.approvals?.summary === 'declined' ? statusDot('off', t('updates.decision.declined')) : g.action === 'install' ? statusDot('good', t('updates.decision.approved')) : g.action === 'detectOnly' ? statusDot('busy', t('updates.decision.detectOnly')) : u.approvals ? statusDot('unknown', t('updates.decision.undecided')) : null),
    c && shown.some(p => p.value) ? segments(shown, { label: groupName(g) }) : null,
    h('p', { class: 'small muted' }, [!c ? t('updates.groups.noComputers') : done ? t('updates.groups.done', { count: c.installed }) : shown.filter(p => p.value).map(p => p.text).join(' · ') || t('updates.groups.notNeeded'),
      g.deadline && t('updates.groups.deadline', { date: fmt.date(g.deadline) })].filter(Boolean).join(' · ')));
  }));
}

/** Was bisher entschieden wurde, neueste zuerst. */
function historyList(items) {
  const DOT = { install: 'good', detectOnly: 'busy', declined: 'critical', withdrawn: 'off' };
  const line = (d) => h('li', {}, h('span', { class: ['dot', 'dot-' + (DOT[d.action] || 'unknown')], 'aria-hidden': 'true' }), h('div', {},
    h('strong', {}, t('updates.history.' + d.action)), ' ', d.groups === null ? t('updates.history.all') : d.groups.length ? t('updates.history.for', { groups: fmt.list(d.groups.map(groupName)) }) : '',
    h('p', { class: 'small muted' }, [d.actor?.name, d.deadline && t('updates.groups.deadline', { date: fmt.date(d.deadline) })].filter(Boolean).join(' · '), d.rollout?.name ? [d.actor?.name ? ' · ' : '', h('a', { href: '#/verteilung/' + seg(d.rollout.id) }, d.rollout.name)] : null),
    d.comment ? h('blockquote', { class: 'quote' }, d.comment) : null), h('span', { class: 'timeline-when small muted' }, ago(d.at)));
  const list = (from) => h('ul', { class: 'timeline' }, from.map(line));
  return items.length <= 5 ? list(items) : [list(items.slice(0, 5)), h('details', { class: 'more' }, h('summary', {}, t('updates.history.older', { count: items.length - 5 })), list(items.slice(5)))];
}

const FILE_STATE = { ready: 'good', loading: 'busy', queued: 'busy', missing: 'unknown', failed: 'critical' };

/** Seite eines Updates. */
export default {
  id: 'updates.detail', route: '/updates/:id', parent: 'updates', permission: 'updates.view',
  render(el, ctx) {
    const id = ctx.params.id;
    const body = h('div', {}, loading());
    let shown = '';

    async function load(quiet = false) {
      const opts = { signal: ctx.signal, background: quiet };
      try {
        const u = await api.get('/updates/' + seg(id), opts);
        const [history, rollouts] = await Promise.all([
          api.get('/approvals/history/' + seg(id), opts).then(r => r.items), api.get('/rollouts', { ...opts, query: { 'filter.update': id, limit: 20 } }).then(r => r.items)]);
        const seen = JSON.stringify([u, history, rollouts]);
        if (quiet && seen === shown) return;
        shown = seen;
        keepFocus(body, () => draw(u, history, rollouts));
      } catch (e) {
        if (isAbort(e)) return;
        if (e.status === 404) { ctx.missing(); return; }
        if (!quiet) replace(body, errorNotice(e, () => load()));
      }
    }

    function draw(u, history, rollouts) {
      ctx.title(shortName(u));
      const act = async (fn) => { if (await fn([u])) load(true); };
      const summary = u.approvals?.summary;
      const newest = u.superseded ? newestOf(u.supersededBy) : null;
      const rollout = rollouts.find(isOpen);
      const counts = u.computers?.counts;
      const url = articleUrl(u);
      const failed = h('div', {});
      const actions = [
        can('updates.approve') && u.deployable && summary !== 'declined' ? button({ label: 'updates.approve', icon: 'check', kind: u.superseded ? undefined : 'primary', size: 'large', focus: 'approve', onClick: () => act(approve) }) : null,
        can('updates.decline') && summary !== 'declined' && !u.expired ? button({ label: 'updates.decline', icon: 'block', size: 'large', focus: 'decline', onClick: () => act(decline) }) : null,
        (summary === 'declined' ? can('updates.decline') : can('updates.approve') && u.approvals?.approvedGroups > 0) ? button({ label: 'updates.reset', icon: 'undo', kind: 'ghost', size: 'large', focus: 'reset', onClick: () => act(reset) }) : null,
      ];
      replace(body, breadcrumb([{ text: t('ui.nav.updates'), href: ctx.listHref('/updates') }, { text: shortName(u) }]),
        h('header', { class: 'upd-head' },
          h('div', { class: 'chips' }, severity(u.severity), u.classification ? chip(u.classification.name) : null, u.products.map(p => chip(p.name)), u.beta ? chip(t('updates.beta'), { tone: 'warning' }) : null),
          h('h1', {}, plainTitle(u)),
          h('div', { class: 'upd-verdict' }, decision(u), actions.some(Boolean) ? h('div', { class: 'upd-actions' }, actions) : null)),
        h('div', { class: 'stack upd-notices' },
          newest ? notice('info', [h('strong', {}, t('updates.superseded.title')), ' ', t('updates.superseded.text')], h('a', { class: 'btn btn-small', href: '#/updates/' + seg(newest.id) }, t('updates.superseded.open', { name: shortName(newest) }))) : null,
          u.expired ? notice('warning', t('updates.expiredText')) : !u.deployable ? notice('warning', t('updates.unusableText')) : null,
          rollout ? notice(rollout.state === 'paused' ? 'warning' : 'info', t(rollout.state === 'paused' ? 'updates.inRollout.paused' : 'updates.inRollout.running', { name: rollout.name }), h('a', { class: 'btn btn-small', href: '#/verteilung/' + seg(rollout.id) }, t('updates.show'))) : null),
        counts ? h('section', { class: 'card upd-answer' }, h('p', { class: 'answer-title' }, answer(u)),
          isKnown(counts) ? [segments(named(counts), { size: 'large' }), legend(named(counts)), counts.notApplicable ? h('p', { class: 'small muted' }, t('updates.answer.others', { count: counts.notApplicable })) : null] : null, failed) : null,
        h('div', { class: 'with-aside aside-wide upd-columns' },
          h('div', { class: 'stack' },
            card({ title: t('updates.about.title'), body: [
              u.description ? h('p', { class: 'upd-description' }, u.description) : h('p', { class: 'muted' }, t('updates.about.none')),
              h('ul', { class: 'upd-facts' },
                h('li', {}, icon('power', { size: 18 }), h('span', {}, t('updates.rebootText.' + u.reboot))),
                h('li', {}, icon(u.canUninstall ? 'undo' : 'lock', { size: 18 }), h('span', {}, t(u.canUninstall ? 'updates.uninstall.yes' : 'updates.uninstall.no'))),
                u.createdAt ? h('li', {}, icon('calendar', { size: 18 }), h('span', {}, t('updates.about.published', { date: fmt.date(u.createdAt), imported: fmt.date(u.importedAt) }))) : null,
                u.hasEula ? h('li', {}, icon('note', { size: 18 }), h('span', {}, t('updates.about.eula'))) : null),
              url ? h('div', { class: 'upd-article' }, h('p', {}, t(u.kb ? 'updates.about.article' : 'updates.about.more', { kb: u.kb || '' })), copyLine(url)) : null,
              u.uninstallNotes ? h('details', { class: 'more' }, h('summary', {}, t('updates.uninstall.notes')), h('p', {}, u.uninstallNotes)) : null,
            ] }),
            card({ title: t('updates.files.title', { count: u.files.length, size: fmt.bytes(u.size) }), body: u.files.length ? [
              h('ul', { class: 'upd-files' }, u.files.slice(0, 8).map(f => h('li', {}, icon('file', { size: 17 }), h('span', { class: 'upd-file-name' }, f.name), h('span', { class: 'muted' }, fmt.bytes(f.size)), f.state ? statusDot(FILE_STATE[f.state] || 'unknown', t('updates.files.' + f.state)) : null))),
              u.files.length > 8 ? h('p', { class: 'muted small' }, t('updates.files.more', { count: u.files.length - 8 })) : null,
            ] : emptyState({ compact: true, icon: 'file', title: t('updates.files.none') }) }),
            u.supersedes.length || u.supersededBy.length ? card({ title: t('updates.chain.title'), body: h('div', { class: 'stack' },
              u.supersededBy.length ? h('div', {}, h('p', {}, t('updates.chain.by')), relation(u.supersededBy)) : null,
              u.supersedes.length ? h('div', {}, h('p', {}, t('updates.chain.of')), relation(u.supersedes)) : null) }) : null),
          h('div', { class: 'aside-cards' },
            card({ title: t('updates.groups.title'), body: groupTable(u) }),
            card({ title: t('updates.history.title'), body: history.length ? historyList(history) : h('p', { class: 'muted' }, t('updates.history.none')) }))));
      if (counts?.failed && can('computers.view')) {
        loadFailed([u.id], { signal: ctx.signal }).then(d => { if (d.items.length) add(failed, h('h2', { class: 'card-title upd-failed-title' }, t('updates.failed.title', { computers: computersText(d.total) })), failedList(d)); }).catch(e => { if (!isAbort(e)) console.warn(e); });
      }
    }

    const later = debounce(() => load(true), 500);
    ctx.onDispose(live.on('approvals', (x) => { if (!x?.update || x.update === id) later(); }));
    ctx.onDispose(live.on('catalog', later));
    ctx.onDispose(() => later.cancel());
    el.append(body);
    load();
  },
};
