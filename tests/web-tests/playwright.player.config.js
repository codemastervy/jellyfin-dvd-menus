import { defineConfig } from '@playwright/test';

// The web player alone, against a pretend server in the test itself: no Jellyfin, no Docker, a few seconds.
export default defineConfig({
    testDir: './player',
    timeout: 20_000,
    reporter: 'list',
    use: { viewport: { width: 900, height: 600 } },
    projects: [
        { name: 'chromium', use: { browserName: 'chromium' } },
        { name: 'webkit', use: { browserName: 'webkit' } }
    ]
});
