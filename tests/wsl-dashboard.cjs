// Run from Windows with a published Linux executable and a running WSL distro.
// The server and private launcher live in Linux. The browser runs on Windows.
const {chromium}=require('playwright');
const {spawn,execFileSync}=require('node:child_process');
const {resolve}=require('node:path');
const {pathToFileURL}=require('node:url');
const {createInterface}=require('node:readline');
const {once}=require('node:events');
const assert=require('node:assert/strict');

async function test(executable, distro){
    assert.equal(process.platform,'win32');
    const prefix=['-d',distro,'--cd','/tmp','--exec'];
    const wsl=(...args)=>execFileSync('wsl.exe',[...prefix,...args],{encoding:'utf8',windowsHide:true}).trim();
    const linux=wsl('wslpath','-u',resolve(executable));
    const server=spawn('wsl.exe',[...prefix,'timeout','-s','INT','-k','5','60','sh','-c',
        'echo $$; export REVIEWLOOP_HOME=/tmp/rl-empty-$$; exec "$1" ui --no-browser','sh',linux],
        {windowsHide:true,stdio:['ignore','pipe','inherit']});
    const exit=once(server,'exit');
    let pid, browser;
    try {
        let launcher, origin;
        for await(const line of createInterface({input:server.stdout})){
            if(/^\d+$/.test(line)) pid=line;
            if(line.startsWith('ReviewLoop ')) origin=line.match(/http:\/\/127\.0\.0\.1:\d+$/)?.[0];
            if(line.includes('browser: ')){launcher=line.split('browser: ')[1];break;}
        }
        assert(pid && launcher && origin,'No WSL dashboard launch ticket.');
        const windows=wsl('wslpath','-w',launcher);
        browser=await chromium.launch({channel:'msedge'});
        const page=await browser.newPage();
        // WSL may still be establishing localhost forwarding after Kestrel
        // starts. Check only the public page before submitting the ticket once.
        const deadline=Date.now()+15000;
        while(true){
            const response=await page.request.get(origin,{timeout:1500,maxRedirects:0}).catch(()=>null);
            if(response){
                assert.equal(response.status(),200);
                assert.match(await response.text(),/ReviewLoop/);
                break;
            }
            assert(Date.now()<deadline,'No WSL localhost forwarding to the dashboard.');
            await new Promise(resolve=>setTimeout(resolve,250));
        }
        await page.goto(pathToFileURL(windows).href);
        await page.locator('#connection').filter({hasText:'Local'}).waitFor({timeout:15000});
        assert.equal(await page.locator('#count').innerText(),'0');
        assert.equal(new URL(page.url()).origin,origin);
        console.log('Windows Edge opened the WSL launcher and authenticated to the Linux dashboard.');
    } finally {
        await browser?.close();
        if(pid && server.exitCode===null)
            wsl('sh','-c','if [ "$(readlink /proc/$1/exe)" = "$2" ]; then kill -INT "$1"; fi','sh',pid,linux);
        const [code]=await exit;
        assert.equal(code,0,'WSL dashboard did not exit gracefully.');
    }
}
test(...process.argv.slice(2)).catch(e=>{console.error(e);process.exitCode=1;});
