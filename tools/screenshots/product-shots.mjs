// SPDX-License-Identifier: MIT
// Bilder für README und Webseite: Ansichten der Demo in doppelter Auflösung.
//
//   dotnet build Vorrat.slnx -c Release
//   node tools/screenshots/product-shots.mjs <ordner> --language en --schemes light,dark
//   python3 tools/screenshots/shrink.py <ordner> docs/assets/screenshots        (1600 Pixel breit, 256 Farben)
//   node tools/screenshots/product-shots.mjs <ordner>/de --language de --schemes light
//   python3 tools/screenshots/shrink.py <ordner>/de docs/assets/screenshots/de
//   node tools/screenshots/banner.mjs                                           (Titelbild, nimmt overview-light.png)
//
// Ergebnis: <ordner>/<ansicht>-<light|dark>.png. Eine neue Ansicht kommt in VIEWS.

import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { openStage } from './stage.mjs';

const { values, positionals } = parseArgs({ allowPositionals: true, options: { language: { type: 'string', default: 'en' }, schemes: { type: 'string', default: 'light,dark' }, only: { type: 'string' } } });
if (positionals.length !== 1) { console.error('Aufruf: node tools/screenshots/product-shots.mjs <ordner> [--language en|de|es|fr|zh-Hans] [--schemes light,dark] [--only name,name]'); process.exit(2); }
const folder = resolve(positionals[0]);
mkdirSync(folder, { recursive: true });

const stage = await openStage(values.language);

const group = async (p, wave, n = 0) => (await p.api('/computer-groups')).items.filter(g => g.wave === wave)[n].id;
/** Blättert so weit, dass das Element mit etwas Abstand oben steht. */
const top = (p, selector) => p.evaluate(s => { const main = document.querySelector('.main'); main.scrollTop += document.querySelector(s).getBoundingClientRect().top - main.getBoundingClientRect().top - 12; }, selector);

/** Ein Rechner stellt sich am Windows-Zugang vor, wie Windows es beim ersten Kontakt tut. */
async function report(name) {
  const ns = 'http://www.microsoft.com/SoftwareDistribution/Server/SimpleAuthWebService';
  await fetch(stage.server.clientUrl + '/SimpleAuthWebService/SimpleAuth.asmx', {
    method: 'POST', headers: { 'Content-Type': 'text/xml; charset=utf-8', SOAPAction: `"${ns}/GetAuthorizationCookie"` },
    body: `<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><GetAuthorizationCookie xmlns="${ns}"><clientId>${crypto.randomUUID()}</clientId><dnsName>${name}</dnsName></GetAuthorizationCookie></s:Body></s:Envelope>`,
  });
}

/** Ansicht → Seite in Stellung bringen. */
const VIEWS = {
  overview: p => p.go('uebersicht'),
  updates: p => p.go('updates'),
  'update-detail': async p => {
    const failed = (await p.api('/updates?limit=100&filter.computerState=failed')).items;
    await p.go('updates/' + failed.find(u => u.severity === 'critical').id);
  },
  rollout: p => p.go('verteilung'),
  computers: p => p.go('rechner'),
  'maintenance-windows': async p => { await p.go('rechner/gruppen/' + await group(p, 'production', 1)); await p.calm(); await top(p, '.grp-outlook'); },
  connect: async p => {
    await p.go('anbinden');
    await p.locator('.sup-option').last().click();
    await p.locator('[name=address]').fill('https://updates.plant.example:8531');
    const next = p.locator('.wiz-foot .btn-primary');
    await next.click();
    await p.locator('[name=groupId]').waitFor();
    await next.click();
    await p.locator('.con-wait').waitFor();
    await p.waitForTimeout(600);
    await report('LINE3-HMI01');
    await p.locator('.con-new li').first().waitFor();
    await p.evaluate(() => /** @type {HTMLElement} */ (document.activeElement)?.blur());
  },
  transfer: p => p.go('uebergabe'),
  evidence: async p => p.go('nachweis?gruppe=' + await group(p, 'pilot')),
};

try {
  const wanted = Object.keys(VIEWS).filter(name => !values.only || values.only.split(',').includes(name));
  const schemes = values.schemes.split(',');
  const pages = {};
  for (const scheme of schemes) pages[scheme] = await stage.page({ colorScheme: scheme });
  // „connect“ zuletzt: Dabei meldet sich ein neuer Rechner, und der änderte sonst die Zahlen auf den übrigen Bildern
  for (const late of [false, true]) {
    for (const scheme of schemes) for (const name of wanted.filter(n => (n === 'connect') === late)) {
      const page = pages[scheme];
      await page.calm();
      await VIEWS[name](page);
      await page.calm();
      // der Zeiger steht sonst auf einer Zeile und hebt sie hervor
      await page.mouse.move(1355, 895);
      await page.evaluate(() => { const e = /** @type {HTMLElement} */ (document.activeElement); if (e !== document.body) e.blur(); });
      await page.waitForTimeout(400);
      await page.screenshot({ path: join(folder, `${name}-${scheme}.png`), animations: 'disabled' });
      console.log(name, scheme);
    }
  }
} finally {
  await stage.close();
}
