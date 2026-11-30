#!/usr/bin/env node
/*
 * Browser test of the DVD Menus item page in the real Jellyfin web client: signs in, opens a
 * disc's page, checks the line under the buttons ("DVD · Original disc · 4.4 GB", or a version
 * picker when the library has the same disc twice), picks a version and plays it with menus.
 *
 *   tools/jellyfin-versions-test.js <jellyfin url> <user> <password> <itemId> [--pick compressed|original]
 *                                   [--expect-versions n] [--shots dir] [--chrome path]
 *
 * With --pick compressed the test also checks that a compressed title plays from its file
 * (state.media, second video playing). With --compress keep|delete (an administrator, on an ISO
 * with no compressed copy) it compresses the disc from the item page instead, deleting the ISO
 * afterwards with "delete", and waits for the job to finish (--compress-minutes, default 30).
 * Needs Google Chrome and Node 22; no npm packages.
 * Exit code 0 when everything passed.
 */
'use strict';

const { spawn } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const t0 = Date.now();
const log = (text) => console.log(`${((Date.now() - t0) / 1000).toFixed(1).padStart(6)}s  ${text}`);

function parseArgs(argv) {
    const args = { positional: [] };
    for (let i = 0; i < argv.length; i++) {
        if (argv[i].startsWith('--')) { args[argv[i].slice(2)] = argv[++i]; } else { args.positional.push(argv[i]); }
    }
    return args;
}

class Page {
    constructor(ws) {
        this.ws = ws;
        this.id = 0;
        this.pending = new Map();
        this.errors = [];
        ws.addEventListener('message', (e) => {
            const msg = JSON.parse(e.data);
            if (msg.id && this.pending.has(msg.id)) {
                const { resolve, reject } = this.pending.get(msg.id);
                this.pending.delete(msg.id);
                if (msg.error) { reject(new Error(msg.error.message)); } else { resolve(msg.result); }
            } else if (msg.method === 'Runtime.exceptionThrown') {
                this.errors.push(msg.params.exceptionDetails.exception?.description || msg.params.exceptionDetails.text);
            }
        });
    }

    static async open(debugPort) {
        const res = await fetch(`http://127.0.0.1:${debugPort}/json/new?about:blank`, { method: 'PUT' });
        const target = await res.json();
        const ws = new WebSocket(target.webSocketDebuggerUrl);
        await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
        const page = new Page(ws);
        await page.send('Page.enable');
        await page.send('Runtime.enable');
        await page.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 800, deviceScaleFactor: 1, mobile: false });
        return page;
    }

    send(method, params = {}) {
        const id = ++this.id;
        this.ws.send(JSON.stringify({ id, method, params }));
        return new Promise((resolve, reject) => this.pending.set(id, { resolve, reject }));
    }

    async eval(expression) {
        const r = await this.send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
        if (r.exceptionDetails) { throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text); }
        return r.result.value;
    }

    async waitFor(what, expression, timeoutMs = 20000) {
        const started = Date.now();
        for (;;) {
            let value;
            try { value = await this.eval(expression); } catch (e) { value = false; }
            if (value) { log(`ok    ${what}`); return value; }
            if (Date.now() - started > timeoutMs) { throw new Error(`timed out: ${what}`); }
            await sleep(200);
        }
    }

    async screenshot(file) {
        if (!file) { return; }
        const r = await this.send('Page.captureScreenshot', { format: 'png' });
        fs.writeFileSync(file, Buffer.from(r.data, 'base64'));
        log(`shot  ${file}`);
    }
}

async function main() {
    const args = parseArgs(process.argv.slice(2));
    const [base, user, password, itemId] = args.positional;
    if (!itemId) {
        console.error('usage: tools/jellyfin-versions-test.js <jellyfin url> <user> <password> <itemId> [--pick compressed|original] [--expect-versions n] [--shots dir]');
        process.exit(2);
    }

    const shots = args.shots ? path.resolve(args.shots) : null;
    if (shots) { fs.mkdirSync(shots, { recursive: true }); }
    const shot = (name) => shots && path.join(shots, `${name}.png`);
    const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'dvdm-jf-chrome-'));
    const port = 9300 + Math.floor(Math.random() * 500);
    const chrome = spawn(args.chrome || 'google-chrome', [
        '--headless=new', `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`,
        '--autoplay-policy=no-user-gesture-required', '--no-first-run', '--no-proxy-server', '--mute-audio', 'about:blank'
    ], { stdio: 'ignore' });

    let failed = false;
    try {
        for (let i = 0; i < 50; i++) {
            try { await fetch(`http://127.0.0.1:${port}/json/version`); break; } catch (e) { await sleep(200); }
        }
        const page = await Page.open(port);

        // Sign in through the web client's own form.
        await page.send('Page.navigate', { url: `${base.replace(/\/$/, '')}/web/#/login` });
        await page.waitFor('the login form', "!!document.querySelector('#txtManualName')", 40000);
        await page.eval(`(() => {
            const set = (sel, v) => { const i = document.querySelector(sel); i.value = v; i.dispatchEvent(new Event('input', { bubbles: true })); };
            set('#txtManualName', ${JSON.stringify(user)});
            set('#txtManualPassword', ${JSON.stringify(password)});
            document.querySelector('.manualLoginForm .button-submit, .manualLoginForm button[type=submit]').click();
        })()`);
        await page.waitFor('signed in', 'window.ApiClient && !!ApiClient.accessToken()', 30000);
        await page.waitFor('the DVD Menus script is loaded', '!!window.DvdMenus', 20000);

        // The item page and the line under its buttons.
        await page.eval(`location.hash = '#/details?id=${itemId}'`);
        const line = await page.waitFor('the DVD line under the buttons',
            "(() => { const l = document.querySelector('.itemDetailPage:not(.hide) .dvdm-version'); return l && l.textContent.trim(); })()", 30000);
        // The picker in use: Jellyfin's own (relabelled) when it shows one, else the line's.
        const PICKER = "(() => { const jf = document.querySelector('.itemDetailPage:not(.hide) .selectSource'); " +
            "if (jf && jf.options.length > 1 && !jf.closest('.hide')) { return jf; } " +
            "const own = document.querySelector('.itemDetailPage:not(.hide) .dvdm-version-select'); return own && own.style.display !== 'none' ? own : null; })()";
        await sleep(1500); // Jellyfin fills its picker after the page renders
        const options = await page.eval(`(() => { const s = ${PICKER}; return s ? [...s.options].map(o => o.textContent) : []; })()`);
        const pickers = await page.eval("[...document.querySelectorAll('.itemDetailPage:not(.hide) .selectSource, .itemDetailPage:not(.hide) .dvdm-version-select')].filter(s => s.offsetParent && s.style.display !== 'none' && s.options.length > 1).length");
        if (pickers > 1) { throw new Error(`${pickers} version pickers are visible; there should be one`); }
        log(`info  line: "${line.replace(/\s+/g, ' ')}"${options.length ? `, versions: ${options.join(' | ')}` : ''}`);
        await page.screenshot(shot('item-page'));

        const expected = Number(args['expect-versions'] || 0);
        if (expected && Math.max(1, options.length) !== expected) {
            throw new Error(`expected ${expected} version(s), the page offers ${Math.max(1, options.length)}`);
        }
        const discOnly = await page.eval("!!document.querySelector('.itemDetailPage:not(.hide) .mainDetailButtons.dvdm-disc-only')");
        log(`info  Play hidden for a disc-only title: ${discOnly}`);
        if (discOnly) {
            // Jellyfin's audio and subtitle pickers only apply to its Play; the disc's tracks are listed instead.
            const tracks = await page.waitFor('the disc\'s tracks are listed',
                "(() => { const t = document.querySelector('.itemDetailPage:not(.hide) .dvdm-tracks'); return t && t.offsetParent && t.innerText.trim(); })()");
            log(`info  tracks: "${tracks.replace(/\s+/g, ' ')}"`);
            const pickers = await page.eval("[...document.querySelectorAll('.itemDetailPage:not(.hide) .selectAudioContainer, .itemDetailPage:not(.hide) .selectSubtitlesContainer')].filter(e => e.offsetParent).length");
            if (pickers) { throw new Error(`${pickers} of Jellyfin's audio/subtitle pickers are still shown on a disc-only title`); }
            log('ok    Jellyfin\'s audio and subtitle pickers are hidden');
        }

        if (args.compress) {
            await page.eval("document.querySelector('.itemDetailPage:not(.hide) .dvdm-compress-open').click()");
            await page.waitFor('the compress panel opens with its Start button',
                "(() => { const p = document.querySelector('.itemDetailPage:not(.hide) .dvdm-compress'); return p && p.offsetParent && [...p.querySelectorAll('button')].some(b => b.textContent === 'Start'); })()");
            await page.screenshot(shot('compress-offer'));
            if (args.compress === 'delete') {
                await page.eval("document.querySelector('.itemDetailPage:not(.hide) .dvdm-compress input[type=checkbox]').click()");
            }
            await page.eval("[...document.querySelectorAll('.itemDetailPage:not(.hide) .dvdm-compress button')].find(b => b.textContent === 'Start').click()");
            await page.waitFor('the job runs and shows its progress',
                "(() => { const p = document.querySelector('.itemDetailPage:not(.hide) .dvdm-compress'); return p && /Compressing this disc/.test(p.innerText) && p.querySelector('.dvdm-compress-bar'); })()");
            const finished = await page.waitFor('the job finishes',
                "(() => { const p = document.querySelector('.itemDetailPage:not(.hide) .dvdm-compress'); if (!p) { return false; } " +
                "const t = p.innerText; return /Compressing this disc/.test(t) ? false : t; })()",
                Number(args['compress-minutes'] || 30) * 60000);
            await page.screenshot(shot('compress-finished'));
            log(`info  panel: "${finished.replace(/\s+/g, ' ')}"`);
            if (!/^Compressed/.test(finished)) { throw new Error('the job did not finish as compressed'); }
            if (args.compress === 'delete' && !/original ISO was deleted/.test(finished)) { throw new Error('the panel does not say the original was deleted'); }
        }

        if (args.pick) {
            if (options.length) {
                const picked = await page.eval(`(() => {
                    const s = ${PICKER};
                    const o = [...s.options].find(o => o.textContent.startsWith(${JSON.stringify(args.pick === 'compressed' ? 'Compressed' : 'Original')}));
                    if (!o) { return null; }
                    s.value = o.value; s.dispatchEvent(new Event('change'));
                    return o.textContent;
                })()`);
                if (!picked) { throw new Error(`no ${args.pick} version to pick`); }
                log(`ok    picked "${picked}"`);
                await sleep(500);
                const shown = await page.eval("document.querySelector('.itemDetailPage:not(.hide) .dvdm-version-label').textContent");
                if (!shown.includes(picked)) { throw new Error(`the line says "${shown}" after picking "${picked}"`); }
                log(`ok    the line follows the pick: "${shown}"`);
            }

            await page.eval("document.querySelector('.itemDetailPage:not(.hide) .dvdmBtnPlayMenus').click()");
            await page.waitFor('the DVD player opens and its stream plays',
                "(() => { const v = document.querySelector('.dvdm-root .dvdm-video:not(.dvdm-media)'); return v && v.currentTime > 0.3; })() || (() => { const m = document.querySelector('.dvdm-root .dvdm-media'); return m && m.currentTime > 0.3; })()", 40000);
            if (args.pick === 'compressed') {
                await page.waitFor('a compressed title plays from its file',
                    "(() => { const m = document.querySelector('.dvdm-root .dvdm-media'); return m && !m.classList.contains('dvdm-off') && m.currentTime > 1; })()", 40000);
            }
            await sleep(1000);
            await page.screenshot(shot('playing-' + args.pick));
        }

        if (page.errors.length) { log(`info  page errors: ${page.errors.slice(0, 5).join(' / ')}`); }
        log('ALL PASSED');
    } catch (e) {
        failed = true;
        log(`FAIL  ${e.message}`);
    } finally {
        chrome.kill();
        await sleep(300);
        fs.rmSync(profile, { recursive: true, force: true });
    }
    process.exit(failed ? 1 : 0);
}

main();
