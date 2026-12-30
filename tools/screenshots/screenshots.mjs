// SPDX-License-Identifier: MIT
// Fotografiert die Oberfläche für Doku und Sichtprüfung: startet die Demo auf 127.0.0.1 und öffnet die Seiten headless.
//
//   npm ci --prefix tests/e2e            (einmalig, bringt playwright-core; ein installierter Chrome oder Edge genügt)
//   dotnet build Vorrat.slnx
//   node tools/screenshots/screenshots.mjs <ordner> [--languages en,de] [--schemes light,dark] [--width 1360] [--height 860] [--pages uebersicht,benutzer] [--full]
//
// Mit --full reicht das Bild bis zum Ende der Seite. Ergebnis: <ordner>/<seite>.<sprache>.<light|dark>.png. Es erscheinen nur die erfundenen Daten der Demo. Die Seite
// verwaltung/system fehlt absichtlich in der Vorgabe: Sie nennt den Namen dieses Rechners.

import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { missing, openBrowser, startServer } from '../../tests/e2e/support.mjs';
import { LOCALES } from './stage.mjs';

const PAGES = ['uebersicht', 'updates', 'verteilung', 'verteilung/neu', 'verteilung/wellen', 'verteilung/regeln', 'rechner', 'rechner/gruppen', 'anbinden', 'nachweis', 'abgleich', 'abgleich/auswahl', 'abgleich/dateien',
  'uebergabe', 'uebergabe/ausgeben', 'uebergabe/einlesen', 'uebergabe/partner', 'erste-schritte', 'benutzer', 'benutzer/gruppen', 'benutzer/rollen', 'benutzer/sitzungen', 'benutzer/api-zugaenge', 'benutzer/anmeldedienste',
  'verwaltung/verlauf', 'verwaltung/einstellungen', 'verwaltung/ereignisse', 'verwaltung/alarme', 'verwaltung/alarmverlauf', 'verwaltung/mail', 'verwaltung/mitteilungen', 'verwaltung/aufgaben', 'verwaltung/sicherung', 'konto', 'info'];

const { values, positionals } = parseArgs({ allowPositionals: true, options: {
  languages: { type: 'string', default: 'en' }, schemes: { type: 'string', default: 'light' },
  width: { type: 'string', default: '1360' }, height: { type: 'string', default: '860' }, pages: { type: 'string', default: PAGES.join(',') }, full: { type: 'boolean', default: false } } });
const languages = values.languages.split(',');
const unknown = languages.filter(l => !LOCALES[l]);
if (positionals.length !== 1 || unknown.length) {
  console.error(unknown.length ? 'Unbekannte Sprache: ' + unknown.join(', ') : 'Aufruf: node tools/screenshots/screenshots.mjs <ordner> [Optionen, siehe Kopf der Datei]');
  process.exit(2);
}
const reason = await missing();
if (reason) { console.error(reason); process.exit(1); }

const folder = resolve(positionals[0]);
mkdirSync(folder, { recursive: true });
let count = 0;
for (const language of languages) {
  // je Sprache eine eigene Demo, denn auch die Beispieldaten haben eine Sprache
  const server = await startServer({ demo: true, language });
  const browser = await openBrowser(server.url);
  try {
    for (const colorScheme of values.schemes.split(',')) {
      const page = await browser.page({ locale: LOCALES[language], width: Number(values.width), height: Number(values.height), colorScheme });
      const shot = async (name) => { await page.screenshot({ path: join(folder, `${name}.${language}.${colorScheme}.png`), animations: 'disabled' }); count++; };
      await page.locator('[name=userName]').waitFor();
      await shot('anmeldung');
      await browser.signIn(page, 'admin', server.password());
      await page.locator('.user-button').waitFor();
      for (const name of values.pages.split(',')) {
        await page.goto(`${server.url}/#/${name}`);
        await page.settled();
        // der Inhalt blättert in .main, nicht im Fenster: für das ganze Bild wächst das Fenster
        const height = values.full ? await page.evaluate(() => { const m = document.querySelector('.main'); return Math.min(4000, m.scrollHeight + m.getBoundingClientRect().top); }) : 0;
        if (height) await page.setViewportSize({ width: Number(values.width), height: Math.max(Number(values.height), Math.ceil(height)) });
        await shot(name.replaceAll('/', '-'));
        if (height) await page.setViewportSize({ width: Number(values.width), height: Number(values.height) });
      }
      page.assertClean([401]); // 401: Nachfrage nach der Sitzung vor der Anmeldung
    }
  } finally {
    await browser.close();
    await server.stop();
  }
}
console.log(`${count} Bilder in ${folder}`);
