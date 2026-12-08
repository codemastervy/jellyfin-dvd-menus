import { expect, test } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';

const state = JSON.parse(fs.readFileSync(path.join(import.meta.dirname, '..', '..', 'integration', 'state.json'), 'utf8'));
const base = state.base;
const out = path.join(import.meta.dirname, '..', 'out');
fs.mkdirSync(out, { recursive: true });

test.skip(!state.injected, 'File Transformation is not installed in the integration server');

async function login(page) {
    await page.goto(`${base}/web/#/login`);
    const name = page.locator('#txtManualName');
    const manual = page.locator('button:visible', { hasText: /manual login/i });
    await name.or(manual).first().waitFor({ state: 'visible', timeout: 60_000 });
    if (!(await name.isVisible())) await manual.first().click();
    await name.fill(state.user);
    await page.locator('#txtManualPassword').fill(state.password);
    await page.locator('.manualLoginForm .button-submit').click();
    await page.waitForURL(/#\/home/);
}

const mode = (page) => page.evaluate(() => window.DvdMenus && window.DvdMenus.lastState && window.DvdMenus.lastState.Mode);

/** Root menu reached and held (infinite still), highlight images loaded, video not seeking. */
async function waitForHeldRootMenu(page) {
    await page.waitForFunction(() => {
        const s = window.DvdMenus && window.DvdMenus.lastState;
        if (!s || s.Mode !== 'menu' || !s.Menu || s.Menu.Still !== 255 || s.Menu.Buttons.length !== 4) return false;
        const v = document.querySelector('.dvdm-video');
        const imgs = [...document.querySelectorAll('.dvdm-root img')].filter((i) => i.getAttribute('src'));
        return v && !v.seeking && v.readyState >= 2 && imgs.length > 0 && imgs.every((i) => i.complete && i.naturalWidth > 0);
    }, null, { timeout: 60_000 });
    await page.waitForTimeout(500);
}

test('Disc menu: warning, root menu with highlights, keys, play, Menu key, resume, extra returns to the menu', async ({ page, browserName }) => {
    await login(page);
    await page.goto(`${base}/web/#/details?id=${state.movie}`);
    const open = page.locator('.dvdm-open');
    await open.waitFor({ state: 'visible', timeout: 60_000 });
    await expect(page.locator('.btnPlay').first()).toBeVisible(); // normal Play is still there
    await open.click();
    await expect(page.locator('.dvdm-root')).toBeVisible();

    await waitForHeldRootMenu(page);
    // visual: the stage against the ffmpeg reference frame (compared with SSIM by the CI step)
    await page.locator('.dvdm-stage').screenshot({ path: path.join(out, `root-menu-${browserName}.png`) });
    const geom = await page.evaluate(() => {
        const st = document.querySelector('.dvdm-stage').getBoundingClientRect();
        const b = document.querySelector('.dvdm-btn[data-n="1"]').getBoundingClientRect();
        const m = window.DvdMenus.lastState.Menu;
        const dto = m.Buttons[0];
        return { stage: [st.width, st.height], btn: [b.left - st.left, b.top - st.top, b.width, b.height],
            expect: [dto.X0 * st.width / m.FrameWidth, dto.Y0 * st.height / m.FrameHeight,
                (dto.X1 - dto.X0 + 1) * st.width / m.FrameWidth, (dto.Y1 - dto.Y0 + 1) * st.height / m.FrameHeight] };
    });
    fs.writeFileSync(path.join(out, `geometry-${browserName}.json`), JSON.stringify(geom));
    expect(geom.stage[0] / geom.stage[1]).toBeCloseTo(4 / 3, 2);
    for (let i = 0; i < 4; i++) expect(Math.abs(geom.btn[i] - geom.expect[i])).toBeLessThanOrEqual(1);

    // keys: down moves the highlight (the server agrees)
    await page.keyboard.press('ArrowDown');
    await page.waitForFunction(() => window.DvdMenus.lastState.Menu && window.DvdMenus.lastState.Menu.Highlighted === 2);
    await expect(page.locator('.dvdm-btn[data-n="2"]')).toHaveClass(/dvdm-on/);
    await page.keyboard.press('ArrowUp');
    await page.waitForFunction(() => window.DvdMenus.lastState.Menu && window.DvdMenus.lastState.Menu.Highlighted === 1);

    // Play: the server hands the movie to this browser's Jellyfin player
    // Playwright's Linux WebKit has no H.264 decoder: Jellyfin's player opens and streams, then fails to decode
    // (normal Play fails the same way there). WebKit checks the hand-off; Chrome checks real playback.
    const decodes = browserName !== 'webkit';
    await page.keyboard.press('Enter');
    await page.waitForFunction((decodes) => {
        const v = document.querySelector('video.htmlvideoplayer');
        return v && (!decodes || (v.currentTime > 1 && !v.paused));
    }, decodes, { timeout: 60_000 });
    if (decodes) {
        await expect(page.locator('.dvdm-root')).toBeHidden();
        expect(await mode(page)).toBe('play');

        // M: back to the disc menu, the movie stops
        await page.keyboard.press('m');
        await page.waitForFunction(() => window.DvdMenus.lastState.Mode === 'menu', null, { timeout: 30_000 });
        await expect(page.locator('.dvdm-root')).toBeVisible();
        await page.waitForFunction(() => !document.querySelector('video.htmlvideoplayer'), null, { timeout: 30_000 });
    } else {
        // Jellyfin's player failed to decode (it may or may not report a stop): M, the disc-menu key, works either way
        await page.waitForTimeout(1000);
        await page.keyboard.press('m');
        await page.waitForFunction(() => window.DvdMenus.lastState.Mode === 'menu', null, { timeout: 60_000 });
        await expect(page.locator('.dvdm-root')).toBeVisible();
    }

    // Extras (button 4): a short title; at its end the disc goes back to the menu
    await waitForHeldRootMenu(page);
    await page.locator('.dvdm-btn[data-n="4"]').click();
    await page.waitForFunction(() => window.DvdMenus.lastState.Mode === 'play', null, { timeout: 30_000 });
    await page.waitForFunction(() => window.DvdMenus.lastState.Mode === 'menu', null, { timeout: 90_000 });
    await expect(page.locator('.dvdm-root')).toBeVisible();

    // Exit closes the session
    await page.keyboard.press('Escape');
    await expect(page.locator('.dvdm-root')).toHaveCount(0);
});

test('Complex disc: grid menu by mouse, 16:9 title set reshapes the stage', async ({ page }) => {
    test.skip(!state.complex, 'complex disc not in the library');
    await login(page);
    await page.goto(`${base}/web/#/details?id=${state.complex}`);
    const open = page.locator('.dvdm-open');
    await open.waitFor({ state: 'visible', timeout: 60_000 });
    await open.click();
    // the first-play logo runs out by itself, then the grid menu holds
    await page.waitForFunction(() => {
        const s = window.DvdMenus && window.DvdMenus.lastState;
        return s && s.Mode === 'menu' && s.Menu && s.Menu.Buttons.length === 6;
    }, null, { timeout: 60_000 });
    const aspect = () => page.evaluate(() => {
        const r = document.querySelector('.dvdm-stage').getBoundingClientRect();
        return r.width / r.height;
    });
    expect(await aspect()).toBeCloseTo(4 / 3, 2);
    // hover selects, the server agrees
    await page.locator('.dvdm-btn[data-n="3"]').hover();
    await page.waitForFunction(() => window.DvdMenus.lastState.Menu.Highlighted === 3, null, { timeout: 15_000 });
    // click "wide": the 16:9 title set's menu
    await page.locator('.dvdm-btn[data-n="5"]').click();
    await page.waitForFunction(() => {
        const m = window.DvdMenus.lastState.Menu;
        return m && m.Aspect === '16:9' && m.Buttons.length === 2;
    }, null, { timeout: 30_000 });
    await expect.poll(aspect, { timeout: 10_000 }).toBeCloseTo(16 / 9, 2);
    // its "back" button calls the top menu again (before the 4 s motion menu times out into its title)
    await page.locator('.dvdm-btn[data-n="2"]').click();
    await page.waitForFunction(() => {
        const m = window.DvdMenus.lastState.Menu;
        return m && m.Buttons.length === 6;
    }, null, { timeout: 30_000 });
    expect(await aspect()).toBeCloseTo(4 / 3, 2);
    await page.keyboard.press('Escape');
    await expect(page.locator('.dvdm-root')).toHaveCount(0);
});
