// Called only by Test-Supervision.ps1 with a live FakeCodex fixture.
const { chromium } = require('playwright');
const { spawn } = require('node:child_process');
const { pathToFileURL } = require('node:url');
const { createInterface } = require('node:readline');
const assert = require('node:assert/strict');

async function test(executable, home, mode, id) {
    const server = spawn(executable, ['ui','--no-browser'], {
        windowsHide: true, env: {...process.env, REVIEWLOOP_HOME: home},
        stdio: ['ignore','pipe','inherit']
    });
    let browser;
    const timeout = setTimeout(()=>server.kill(), mode==='release'?83000:55000);
    try {
        let launcher;
        const lines=createInterface({input:server.stdout});
        for await(const line of lines) {
            if(line.includes('browser: ')) { launcher=line.split('browser: ')[1]; break; }
        }
        server.stdout.resume();
        assert(launcher, 'No private launcher was created.');
        const channel=process.env.REVIEWLOOP_BROWSER || (process.platform==='win32'?'msedge':undefined);
        browser = await chromium.launch({channel});
        const page = await browser.newPage({viewport:{width:1250,height:800}});
        const errors = [];
        page.on('pageerror', e=>errors.push(e.message));
        page.setDefaultTimeout(11000);
        await page.goto(pathToFileURL(launcher).href);
        await page.locator('#detail').waitFor();
        const api = new URL('/api/runs', page.url());
        assert.equal((await page.request.get(api.href)).status(), 403);
        const key = await page.evaluate(()=>sessionStorage.getItem('key'));
        if(mode==='release'){
            assert.equal(await page.locator('#runs button').count(),1);
            await page.getByText('Inspect the accepted patch',{exact:false}).first().waitFor();
            const action=new URL('/api/run/'+id+'/actions',page.url());
            const data={action:'resume',message:'',target:null};
            const headers={'X-ReviewLoop':key,Origin:action.origin};
            assert.equal((await page.request.post(action.href,{data,headers})).status(),409);
            page.once('dialog',d=>d.dismiss());
            await page.locator('#resume').click();
            assert.equal(await page.locator('#notice').innerText(),'');
            page.once('dialog',d=>d.accept());
            await page.locator('#resume').click();
            await page.locator('#notice').filter({hasText:'Resume requested'}).waitFor();
            await page.locator('#empty').waitFor({timeout:65000});
            assert.deepEqual(errors,[]);
            return;
        }
        const headers = {'X-ReviewLoop':key, Origin:'https://example.invalid'};
        assert.equal((await page.request.get(api.href,{headers})).status(), 403);
        const other = await browser.newPage();
        const replay=other.waitForResponse(r=>r.url()===new URL('/open',page.url()).href,{timeout:8000});
        await other.goto(pathToFileURL(launcher).href);
        assert.equal((await replay).status(),403);
        await other.close();
        assert.equal(await page.locator('#runs button').count(),2);
        await page.locator('#runs button').filter({hasText:'test repo'}).click();
        await page.locator('#title').filter({hasText:'test repo'}).waitFor();
        assert.equal(await page.locator('#title').innerText(), 'test repo');
        if (process.env.REVIEWLOOP_SCREENSHOT) await page.screenshot({path:process.env.REVIEWLOOP_SCREENSHOT});
        for (const section of ['Goal','Findings','Roles','Changes','Tests','Interventions','Diagnostics']) {
            await page.getByRole('button',{name:section,exact:true}).click();
            if(section==='Changes') await page.getByText('corrected',{exact:false}).first().waitFor();
            if(section==='Interventions') await page.getByText('REVIEWER_OBSERVATION',{exact:false}).first().waitFor();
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
