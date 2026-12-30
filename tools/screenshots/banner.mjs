// SPDX-License-Identifier: MIT
// Rendert banner.html: docs/assets/banner.png (2560×840) und das Vorschaubild für GitHub (1280×640).
//   node tools/screenshots/banner.mjs [<ordner für social-preview.png>] [--shot <bild>]
//
// Ohne --shot steht rechts docs/assets/screenshots/overview-light.png; schöner wird es mit dem Bild aus product-shots.mjs in 1760 Pixel Breite und allen Farben.

import { dirname, join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { findBrowser, loadPlaywright } from '../../tests/e2e/support.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const { values, positionals } = parseArgs({ allowPositionals: true, options: { shot: { type: 'string' } } });
const chromium = await loadPlaywright();
const browser = await chromium.launch({ executablePath: findBrowser(), headless: true });
try {
  for (const [tall, scale, path] of [[false, 2, join(here, '../../docs/assets/banner.png')], ...(positionals[0] ? [[true, 1, join(resolve(positionals[0]), 'social-preview.png')]] : [])]) {
    const page = await browser.newPage({ viewport: { width: 1280, height: 640 }, deviceScaleFactor: scale });
    await page.goto(pathToFileURL(join(here, 'banner.html')).href);
    if (values.shot) await page.evaluate(src => { const img = /** @type {HTMLImageElement} */ (document.querySelector('.shot img')); img.src = src; return img.decode(); }, pathToFileURL(resolve(values.shot)).href);
    if (tall) await page.evaluate(() => document.querySelector('.banner').classList.add('tall'));
    await page.locator('.banner').screenshot({ path });
    console.log(path);
  }
} finally { await browser.close(); }
