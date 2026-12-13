// Called only by Test-Supervision.ps1 with a live FakeCodex fixture.
const { chromium } = require('playwright');
const { spawn } = require('node:child_process');
const { pathToFileURL } = require('node:url');
const { createInterface } = require('node:readline');
const assert = require('node:assert/strict');

async function test(executable, home) {
    const server = spawn(executable, ['ui','--no-browser'], {
        windowsHide: true, env: {...process.env, REVIEWLOOP_HOME: home},
        stdio: ['ignore','pipe','inherit']
    });
    let browser;
    const timeout = setTimeout(()=>server.kill(), 55000);
    try {
        let launcher;
        for await(const line of createInterface({input:server.stdout})) {
            if(line.includes('browser: ')) { launcher=line.split('browser: ')[1]; break; }
        }
        assert(launcher, 'No private launcher was created.');
        browser = await chromium.launch({channel: process.env.REVIEWLOOP_BROWSER || 'msedge'});
        const page = await browser.newPage({viewport:{width:1250,height:800}});
        const errors = [];
        page.on('pageerror', e=>errors.push(e.message));
        page.setDefaultTimeout(11000);
        await page.goto(pathToFileURL(launcher).href);
        await page.locator('#detail').waitFor();
        const api = new URL('/api/runs', page.url());
        assert.equal((await page.request.get(api.href)).status(), 403);
        assert.equal(await page.locator('#title').innerText(), 'test repo');
        if (process.env.REVIEWLOOP_SCREENSHOT) await page.screenshot({path:process.env.REVIEWLOOP_SCREENSHOT});
        for (const section of ['Goal','Findings','Roles','Changes','Tests','Interventions','Diagnostics']) {
            await page.getByRole('button',{name:section,exact:true}).click();
            if(section==='Changes') await page.getByText('corrected',{exact:false}).first().waitFor();
        }
        await page.setViewportSize({width:390,height:844});
        assert(await page.evaluate(()=>document.documentElement.scrollWidth <= innerWidth));
        await page.locator('#control').click();
        await page.locator('#action').selectOption('pause');
        await page.locator('#at').selectOption('BeforeCommit');
        await page.locator('#message').fill('Inspect the accepted patch');
        await page.locator('#send').click();
        await page.locator('#dialog').waitFor({state:'hidden'});
        assert.match(await page.locator('#notice').innerText(),/published/);
        assert.deepEqual(errors,[]);
    } finally {
        clearTimeout(timeout);
        await browser?.close();
        server.kill();
    }
}
test(...process.argv.slice(2)).catch(e=>{ console.error(e);process.exitCode=1; });
