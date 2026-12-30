// SPDX-License-Identifier: MIT
// Bühne für Bilder: startet eine eigene Demo, räumt Hinweise weg und liefert angemeldete Seiten. Oberfläche und Beispieldaten sprechen dieselbe Sprache.

import { missing, openBrowser, startServer } from '../../tests/e2e/support.mjs';

/** Sprachen der Oberfläche und die Einstellung des Browsers dazu. */
export const LOCALES = { en: 'en-US', de: 'de-DE', es: 'es-ES', fr: 'fr-FR', 'zh-Hans': 'zh-CN' };

/**
 * Startet Demo und Browser.
 * @param {string} language eine aus LOCALES
 */
export async function openStage(language) {
  const reason = await missing();
  if (reason) throw new Error(reason);
  const server = await startServer({ demo: true, language, clients: true });
  const browser = await openBrowser(server.url);

  /** Angaben zum Server ohne das Kennzeichen „Demo“. */
  async function dress(route) {
    const answer = await route.fetch();
    await route.fulfill({ response: answer, json: { ...await answer.json(), demo: false, environment: null } });
  }

  /** Angemeldete Seite ohne Hinweise; page.go(Route), page.api(Weg). */
  async function page(o = {}) {
    const p = await browser.page({ locale: LOCALES[language], width: 1360, height: 900, scale: 2, ...o });
    p.on('dialog', d => d.accept());
    await p.route('**/api/v1/info', dress);
    await p.goto(server.url);
    // Über eine leere Seite: Sonst fragt die Oberfläche nach nicht gespeicherten Eingaben
    p.go = async route => { await p.goto('about:blank'); await p.goto(`${server.url}/#/${route}`); await p.settled(); await p.waitForTimeout(500); };
    p.api = path => p.evaluate(async x => (await fetch('/api/v1' + x)).json(), path);
    p.calm = async () => {
      for (let i = 0; i < 12; i++) {
        const close = p.locator('.notices .notice button.btn-icon');
        if (!await close.count()) break;
        await close.last().click().catch(() => {});
        await p.waitForTimeout(250);
      }
    };
    await browser.signIn(p, o.user ?? 'admin', server.password());
    await p.locator('.user-button').waitFor();
    return p;
  }

  return { server, page, close: async () => { await browser.close(); await server.stop(); } };
}
