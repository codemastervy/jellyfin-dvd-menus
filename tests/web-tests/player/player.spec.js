import { expect, test } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';

const web = path.join(import.meta.dirname, '..', '..', '..', 'src', 'Jellyfin.Plugin.DvdMenus', 'Web');
const HTML = `<!doctype html><title>t</title><link rel="stylesheet" href="/DvdMenus/web/dvdmenus.css"><body>
<script>window.ApiClient = { accessToken: () => 'tok', getUrl: (p) => '/' + p };</script><script src="/DvdMenus/web/dvdmenus.js"></script></body>`;
const ITEM = 'a'.repeat(32);

const button = (N) => ({ N, X0: 50, Y0: 50 * N, X1: 300, Y1: 50 * N + 30, Up: N === 1 ? 3 : N - 1, Down: N === 3 ? 1 : N + 1, Left: N, Right: N, Auto: false });
const menu = (more = {}) => ({ ClipId: 'c', H264: null, Aspect: '4:3', Time: 0, Still: 255, NextSync: null, ClipDuration: 0, Buttons: [1, 2, 3].map(button),
    Highlighted: 1, Base: null, FrameWidth: 720, FrameHeight: 480, Restart: false, ...more });

/** A pretend server: one session; keeps every request. */
async function serve(page, { create = async () => {}, settings = { DefaultToMenu: false, SkipWarnings: false }, status = {} } = {}) {
    const log = [];
    let version = 1, current = 1;
    const state = () => ({ SessionId: 's1', Version: version, Mode: 'menu', Menu: menu({ Highlighted: current }) });
    await page.route('**/*', async (route) => {
        const r = route.request();
        const p = new URL(r.url()).pathname;
        const body = r.postData() ? JSON.parse(r.postData()) : null;
        if (p === '/') return route.fulfill({ contentType: 'text/html', body: HTML });
        if (p.endsWith('dvdmenus.js')) return route.fulfill({ contentType: 'text/javascript', body: fs.readFileSync(path.join(web, 'dvdmenus.js'), 'utf8') });
        if (p.endsWith('dvdmenus.css')) return route.fulfill({ contentType: 'text/css', body: fs.readFileSync(path.join(web, 'dvdmenus.css'), 'utf8') });
        if (!p.startsWith('/DvdMenus/')) return route.fulfill({ status: 404 });
        log.push({ method: r.method(), path: p.slice(10), body });
        const json = (o) => route.fulfill({ contentType: 'application/json', body: JSON.stringify(o) });
        const failed = status[r.method() + ' ' + p.slice(10)];
        if (failed) return route.fulfill({ status: failed });
        if (p === '/DvdMenus/UserSettings') {
            if (r.method() === 'GET') return json(settings);
            Object.assign(settings, body);
            return route.fulfill({ status: 204 });
        }
        if (p === '/DvdMenus/Sessions') { await create(); return json(state()); }
        if (r.method() === 'DELETE') return route.fulfill({ status: 204 });
        if (r.method() === 'GET') return; // the long poll just waits
        if (body.Key === 'down') current = current % 3 + 1;
        if (body.Button) current = body.Button;
        version++;
        return json(state());
    });
    await page.goto('http://player.test/');
    return { log, settings, sent: (f) => log.filter(f) };
}

const open = (page) => page.evaluate((id) => { window.DvdMenus.open(id); }, ITEM);
const input = (e) => e.path.endsWith('/Input');

test('number keys pick a button and Enter presses it once, even when held', async ({ page }) => {
    const s = await serve(page);
    await open(page);
    await expect(page.locator('.dvdm-btn')).toHaveCount(3);
    await page.keyboard.press('3');
    await expect(page.locator('.dvdm-btn[data-n="3"]')).toHaveClass(/dvdm-on/);
    await page.keyboard.press('9'); // no such button
    await page.keyboard.down('Enter');
    await page.keyboard.down('Enter');
    await page.keyboard.down('Enter');
    await page.keyboard.up('Enter');
    await expect.poll(() => s.sent(input).length).toBe(2);
    expect(s.sent(input).map((e) => e.body.Key || e.body.Button)).toEqual([3, 'enter']);
});

test('Escape leaves while the menu is still loading and the late session is closed', async ({ page }) => {
    let release;
    const s = await serve(page, { create: () => new Promise((r) => { release = r; }) });
    await open(page);
    await expect(page.locator('.dvdm-msg')).toHaveText(/Loading/);
    await page.keyboard.press('Escape');
    await expect(page.locator('.dvdm-root')).toHaveCount(0);
    release();
    await expect.poll(() => s.sent((e) => e.method === 'DELETE').map((e) => e.path)).toEqual(['Sessions/s1']);
    await expect(page.locator('.dvdm-root')).toHaveCount(0);
});

test('only leaving the page ends the session, not a view change in jellyfin-web', async ({ page }) => {
    const s = await serve(page);
    await open(page);
    await expect(page.locator('.dvdm-btn')).toHaveCount(3);
    const deletes = () => s.sent((e) => e.method === 'DELETE').length;
    // jellyfin-web sends its own bubbling "pagehide" from a view, for example when the movie starts
    await page.evaluate(() => document.body.dispatchEvent(new CustomEvent('pagehide', { bubbles: true })));
    await page.keyboard.press('ArrowDown'); // a round trip, so a wrong DELETE would have arrived
    await expect.poll(() => s.sent(input).length).toBe(1);
    expect(deletes()).toBe(0);
    // Playwright does not see requests sent while a page closes: note them in the page itself
    await page.evaluate(() => {
        const real = window.fetch;
        window.fetch = (u, o) => { localStorage.setItem('last', o.method + ' ' + u + ' ' + o.keepalive); return real(u, o); };
    });
    await page.goto('http://player.test/gone');
    expect(await page.evaluate(() => localStorage.getItem('last'))).toBe('DELETE /DvdMenus/Sessions/s1 true');
});

test('the bar works from the keyboard without pressing disc buttons', async ({ page, browserName }) => {
    test.skip(browserName === 'webkit', 'WebKit tabs to buttons only with the system setting on');
    const s = await serve(page);
    await open(page);
    await expect(page.locator('.dvdm-btn')).toHaveCount(3);
    await page.keyboard.press('Tab');
    await expect(page.locator('.dvdm-barbtn').first()).toBeFocused();
    await expect(page.locator('.dvdm-bar')).toHaveCSS('opacity', '1');
    await page.keyboard.press('Enter');
    await expect.poll(() => s.sent(input).map((e) => e.body)).toEqual([{ Menu: 'root' }]);
});

test('options are loaded, saved, and put back when saving fails', async ({ page }) => {
    const status = {};
    const s = await serve(page, { status, settings: { DefaultToMenu: true, SkipWarnings: false } });
    await open(page);
    await expect(page.locator('.dvdm-btn')).toHaveCount(3);
    await page.getByRole('button', { name: 'Options' }).click();
    const play = page.getByLabel('Play opens the disc menu'), skip = page.getByLabel(/Skip warnings/);
    await expect(play).toBeChecked();
    await expect(skip).not.toBeChecked();
    if (process.env.SHOT) await page.screenshot({ path: `${process.env.SHOT}-${test.info().project.name}.png` });
    await skip.check();
    await expect(page.getByRole('status')).toHaveText('Saved.');
    expect(s.settings).toEqual({ DefaultToMenu: true, SkipWarnings: true });
    status['POST UserSettings'] = 500;
    await play.click();
    await expect(page.getByRole('status')).toHaveText(/Could not save/);
    await expect(play).toBeChecked();
    await page.keyboard.press('Escape'); // closes the options first, then the menu
    await expect(page.locator('.dvdm-options')).toHaveCount(0);
    await expect(page.locator('.dvdm-root')).toHaveCount(1);
    await page.keyboard.press('Escape');
    await expect(page.locator('.dvdm-root')).toHaveCount(0);
});

test('an error can be left at once', async ({ page }) => {
    await serve(page, { status: { 'POST Sessions': 503 } });
    await open(page);
    await expect(page.locator('.dvdm-msg')).toHaveText(/Too many disc menus/);
    await page.keyboard.press('Escape');
    await expect(page.locator('.dvdm-root')).toHaveCount(0);
});

test('everything fits on a phone', async ({ page }) => {
    await page.setViewportSize({ width: 360, height: 640 });
    await serve(page);
    await open(page);
    await expect(page.locator('.dvdm-btn')).toHaveCount(3);
    await page.getByRole('button', { name: 'Options' }).click();
    await expect(page.getByLabel(/Skip warnings/)).toBeVisible();
    for (const b of await page.locator('.dvdm-barbtn, .dvdm-options').all()) {
        const r = await b.boundingBox();
        expect(r.x).toBeGreaterThanOrEqual(0);
        expect(r.x + r.width).toBeLessThanOrEqual(360);
    }
});
