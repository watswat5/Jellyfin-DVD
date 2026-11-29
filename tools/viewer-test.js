#!/usr/bin/env node
/*
 * Browser test of the converter's test viewer: starts `dvdmenus-convert view` on a converted
 * folder, drives the page in headless Chrome, chooses a title from the disc's menu, checks that
 * the compressed file plays and that the VM stays in step with it (drift under 0.5 s), waits for
 * the end and checks that the disc's menu is back.
 *
 *   tools/viewer-test.js <converted folder> [--keys "ArrowDown,Enter"] [--title n]
 *                        [--source iso] [--port 8099] [--shots dir] [--chrome path]
 *
 *   --keys   how to reach the title from the first menu with buttons: a comma-separated list of
 *            keys (ArrowUp/Down/Left/Right, Enter), sent one by one; "wait" pauses 2 s, and
 *            "button:n" presses button n with the mouse. Without it, --title starts that title
 *            from the jump list instead.
 *   --source also opens the original disc beside it and checks "sync to left".
 *
 * Needs Google Chrome (H.264 and AAC; Chromium builds may lack them) and Node 22 (built-in
 * WebSocket); talks to Chrome over the DevTools protocol directly, so no npm packages. Builds
 * nothing: run `dotnet build server/DvdMenus.slnx` first. Exit code 0 when everything passed.
 */
'use strict';

const { spawn } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');

const repo = path.resolve(__dirname, '..');

function parseArgs(argv) {
    const args = { positional: [] };
    for (let i = 0; i < argv.length; i++) {
        if (argv[i].startsWith('--')) { args[argv[i].slice(2)] = argv[++i]; } else { args.positional.push(argv[i]); }
    }
    return args;
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const t0 = Date.now();
const stamp = () => ((Date.now() - t0) / 1000).toFixed(1).padStart(6) + 's';
const log = (text) => console.log(`${stamp()}  ${text}`);

/** Starts a process and resolves with it once a line of its output matches `pattern`. */
function startAndWait(command, args, pattern, timeoutMs, options = {}) {
    return new Promise((resolve, reject) => {
        const child = spawn(command, args, { stdio: ['ignore', 'pipe', 'pipe'], ...options });
        let done = false;
        const timer = setTimeout(() => { if (!done) { done = true; reject(new Error(`${command}: no "${pattern}" in ${timeoutMs} ms`)); } }, timeoutMs);
        const onData = (data) => {
            const m = pattern.exec(data.toString());
            if (m && !done) { done = true; clearTimeout(timer); resolve({ child, match: m }); }
        };
        child.stdout.on('data', onData);
        child.stderr.on('data', onData);
        child.on('exit', (code) => { if (!done) { done = true; clearTimeout(timer); reject(new Error(`${command} exited with ${code}`)); } });
    });
}

/** A minimal Chrome DevTools protocol client for one page. */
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
        await page.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 720, deviceScaleFactor: 1, mobile: false });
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
            if (value) {
                log(`ok    ${what} (${((Date.now() - started) / 1000).toFixed(1)} s)`);
                return Date.now() - started;
            }
            if (Date.now() - started > timeoutMs) { throw new Error(`timed out: ${what}`); }
            await sleep(100);
        }
    }

    async key(key) {
        const codes = { ArrowUp: 38, ArrowDown: 40, ArrowLeft: 37, ArrowRight: 39, Enter: 13, Escape: 27, ' ': 32, '`': 192 };
        const base = { key, code: key, windowsVirtualKeyCode: codes[key] || 0 };
        await this.send('Input.dispatchKeyEvent', { type: 'keyDown', ...base, text: key.length === 1 ? key : (key === 'Enter' ? '\r' : undefined) });
        await this.send('Input.dispatchKeyEvent', { type: 'keyUp', ...base });
    }

    async click(x, y) {
        await this.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y });
        await this.send('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1 });
        await this.send('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1 });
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
    const folder = args.positional[0];
    if (!folder) {
        console.error('usage: tools/viewer-test.js <converted folder> [--keys k1,k2] [--title n] [--source iso] [--port n] [--shots dir]');
        process.exit(1);
    }

    const port = Number(args.port || 8099);
    const shots = args.shots || null;
    if (shots) { fs.mkdirSync(shots, { recursive: true }); }
    const shot = (name) => (shots ? path.join(shots, `viewer-${name}.png`) : null);
    const dll = path.join(repo, 'server/DvdMenus.Convert/bin/Debug/net10.0/dvdmenus-convert.dll');
    const viewArgs = [dll, 'view', path.resolve(folder), '--port', String(port), '--no-browser'];
    if (args.source) { viewArgs.push('--source', path.resolve(args.source)); }

    const cleanup = [];
    let failed = false;
    let lastPage = null;
    try {
        const server = await startAndWait('dotnet', viewArgs, /viewer: (http\S+)/, 30000);
        cleanup.push(() => server.child.kill('SIGINT'));
        const url = server.match[1];
        log(`view  ${url}`);

        const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'viewer-test-chrome-'));
        cleanup.push(() => fs.rmSync(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 }));
        const chrome = await startAndWait(args.chrome || '/usr/bin/google-chrome', [
            '--headless=new', '--remote-debugging-port=0', `--user-data-dir=${profile}`, '--no-first-run',
            '--no-default-browser-check', '--autoplay-policy=no-user-gesture-required', '--no-proxy-server',
            '--mute-audio', '--window-size=1280,720', 'about:blank'
        ], /DevTools listening on ws:\/\/127\.0\.0\.1:(\d+)/, 30000);
        cleanup.unshift(() => chrome.child.kill('SIGKILL'));
        const page = lastPage = await Page.open(Number(chrome.match[1]));

        await page.send('Page.navigate', { url });
        const P = 'window.viewer && window.viewer.left';
        const STATE = `${P} && window.viewer.left.state`;
        const MENU = `${STATE} && window.viewer.left.state.buttons.length > 0 && !window.viewer.left.state.media && document.querySelectorAll('#left .dvdm-btn').length > 0`;
        const MEDIA_PLAYING = `${P} && window.viewer.left.media && !window.viewer.left.mediaVideo.paused && window.viewer.left.mediaVideo.currentTime > 0.5 && window.viewer.left.mediaVideo.videoWidth > 0`;

        // ---- first play: the disc reaches a menu with buttons (through whatever intro it has)
        await page.waitFor('the disc reaches a menu with buttons', MENU, 120000);
        await sleep(1500);
        await page.screenshot(shot('menu'));
        await page.key('`');
        await page.waitFor('` opens the debug panel', "!document.getElementById('debug').classList.contains('hidden')", 3000);

        // ---- choose a title
        await page.eval('window.viewer.maxDriftMs = 0; window.viewer.maxLagMs = 0');
        let chosenAt;
        if (args.keys) {
            const keys = args.keys.split(',');
            for (const [i, k] of keys.entries()) {
                if (k === 'wait') { await sleep(2000); continue; }
                if (k.startsWith('button:')) {
                    const n = Number(k.slice(7));
                    await page.waitFor(`menu button ${n} is there`, `document.querySelector('#left .dvdm-btn[data-id="${n}"]')`, 10000);
                    const box = await page.eval(`(() => { const r = document.querySelector('#left .dvdm-btn[data-id="${n}"]').getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; })()`);
                    chosenAt = Date.now();
                    await page.click(box[0], box[1]);
                } else {
                    chosenAt = Date.now();
                    await page.key(k);
                }
                if (i < keys.length - 1) { await sleep(700); }
            }
            log(`keys  ${args.keys}`);
        } else {
            const number = Number(args.title || 0) || await page.eval("window.viewer.index.titles.filter(t => t.number && t.file).sort((a, b) => a.durationMs - b.durationMs)[0].number");
            chosenAt = Date.now();
            await page.eval(`document.querySelectorAll('#titles .title')[window.viewer.index.titles.findIndex(t => t.number === ${number})].click()`);
            log(`jump  title ${number} from the jump list`);
        }

        await page.waitFor('state.media arrives', `${STATE} && window.viewer.left.state.media`, 15000);
        const switchMs = (await page.waitFor('the compressed file plays in the second video', MEDIA_PLAYING, 20000), Date.now() - chosenAt);
        const media = await page.eval('window.viewer.left.media');
        log(`info  ${media.url} (${media.codec}, ${media.durationMs} ms, starts ${media.startMs} ms), menu -> title ${switchMs} ms`);
        if (!(await page.eval("document.querySelector('#left .dvdm-video:not(.dvdm-media)').classList.contains('dvdm-off')"))) {
            throw new Error('the menu video should be hidden while the file plays');
        }

        await sleep(4000);
        await page.screenshot(shot('title'));

        // ---- the VM follows: sample drift until the end
        const duration = media.durationMs;
        let samples = 0;
        let worstDrift = 0;
        let worstLag = 0;
        let endedAt = null;
        const deadline = Date.now() + duration + 60000;
        while (Date.now() < deadline) {
            const s = await page.eval(`(() => { const v = window.viewer; const l = v.left; const d = v.debug;
                return { media: !!(l.state && l.state.media), g: l.media && l.media.generation, t: l.media ? l.mediaTimeMs() : null, ended: l.mediaVideo.ended,
                         drift: d && d.source === 'file' && !d.catchingUp && d.positionAgeMs < 1500 ? d.driftMs : null,
                         maxDrift: v.maxDriftMs, maxLag: v.maxLagMs, chapter: l.state && l.state.chapter }; })()`);
            if (!s.media) { break; }
            if (s.drift !== null) {
                samples++;
                worstDrift = Math.max(worstDrift, Math.abs(s.drift));
                if (s.drift !== 0) { log(`note  drift ${s.drift} ms: ${await page.eval('JSON.stringify(window.viewer.debug, (k, v) => k === "events" ? undefined : v)')}`); }
            }
            worstLag = Math.max(worstLag, s.maxLag);
            worstDrift = Math.max(worstDrift, s.maxDrift);
            if (s.ended && endedAt === null) { endedAt = Date.now(); }
            await sleep(500);
        }
        if (endedAt === null) { endedAt = Date.now(); }
        log(`info  drift over ${samples} samples: worst ${worstDrift} ms (VM VOBU vs reported position); worst lag ${worstLag} ms (vs the live player time)`);
        if (samples < 3) { throw new Error('too few drift samples'); }
        if (worstDrift >= 500) { throw new Error(`drift ${worstDrift} ms is not under 0.5 s`); }
        log('ok    drift stays under 0.5 s');

        // ---- the end: back to the disc's menu
        const backMs = (await page.waitFor('the menu is back after the end', MENU + " && !document.querySelector('#left .dvdm-video:not(.dvdm-media)').classList.contains('dvdm-off')", 30000), Date.now() - endedAt);
        const pictureMs = (await page.waitFor('the menu stream shows the new menu', `${P} && !window.viewer.left.video.paused && window.viewer.left.playingCc >= window.viewer.left.state.cc`, 15000), Date.now() - endedAt);
        log(`info  end -> menu state ${backMs} ms, -> menu picture ${pictureMs} ms`);
        await sleep(2000);
        await page.screenshot(shot('menu-again'));

        // ---- the jump list, seeking, subtitles drawn in, and (with --source) the comparison
        const longest = await page.eval("window.viewer.index.titles.filter(t => t.number && t.file).sort((a, b) => b.durationMs - a.durationMs)[0]");
        await page.eval(`document.querySelectorAll('#titles .title')[window.viewer.index.titles.findIndex(t => t.number === ${longest.number})].click()`);
        await page.waitFor(`the jump list starts title ${longest.number}`, `${P} && window.viewer.left.state.title === ${longest.number} && window.viewer.left.media && window.viewer.left.mediaTimeMs() > 15000`, 40000);
        const seeksBefore = await page.eval('window.viewer.debug.seeks');
        await page.key('ArrowLeft'); // back 10 s, inside the playlist: the player seeks, the VM jumps back
        await page.waitFor('a backward seek moves the VM back with sector_search', `window.viewer.debug.seeks > ${seeksBefore} && window.viewer.debug.driftMs === 0 && window.viewer.left.mediaTimeMs() < 12000`, 10000);
        if (longest.subtitles.length) {
            await page.eval("window.viewer.left.send({ action: 'subtitle', stream: 1 })");
            await page.waitFor('choosing subtitles restarts the stream with them drawn in', `${P} && window.viewer.left.media.subtitleTrack === 1 && !window.viewer.left.mediaVideo.paused && window.viewer.left.mediaVideo.currentTime > 0.5`, 30000);
            const t = await page.eval('window.viewer.left.mediaTimeMs()');
            if (t < 5000) { throw new Error(`the subtitled stream should carry on where it was, not at ${t} ms`); }
            await page.screenshot(shot('subtitles'));
            await page.eval("window.viewer.left.send({ action: 'subtitle', stream: 0 })");
            await page.waitFor('subtitles off goes back to the copied stream', `${P} && window.viewer.left.media.subtitleTrack === 0 && window.viewer.left.mediaReady && !window.viewer.left.mediaVideo.paused`, 30000);
        }

        if (args.source) {
            await page.eval("document.getElementById('compare').click()");
            await page.waitFor('the source player opens', "window.viewer.right && window.viewer.right.state && window.viewer.right.state.domain !== 'firstplay'", 30000);
            await page.waitFor('the left player is well into the title', `${P} && window.viewer.left.mediaReady && window.viewer.left.mediaTimeMs() > 8000`, 20000);
            await page.eval("document.getElementById('sync').click()");
            await sleep(1000);
            await page.waitFor('sync to left puts the source at the same title and time',
                "window.viewer.right.state.domain === 'title' && window.viewer.right.state.title === window.viewer.left.state.title && " +
                "Math.abs(window.viewer.right.currentTimeMs() - window.viewer.left.currentTimeMs()) < 3000", 30000);
            await sleep(6000); // past the source player's own pending-seek display
            const gap = await page.eval('Math.round(window.viewer.right.currentTimeMs() - window.viewer.left.currentTimeMs())');
            log(`info  source - converted clock after sync: ${gap} ms`);
            if (Math.abs(gap) > 3000) { throw new Error(`after sync the source is ${gap} ms away`); }
            await page.screenshot(shot('compare'));
        }

        const events = await page.eval("[].concat((window.viewer.debug && window.viewer.debug.events) || [], window.viewer.events)");
        if (shots) { fs.writeFileSync(path.join(shots, 'viewer-events.txt'), events.join('\n') + '\n'); }
        if (page.errors.length) { throw new Error('page errors: ' + page.errors.join('; ')); }
        log('ALL PASSED');
    } catch (e) {
        failed = true;
        console.error(`${stamp()}  FAIL  ${e.message}`);
        if (lastPage) {
            try {
                await lastPage.screenshot(shot('failure'));
                const events = await lastPage.eval("[].concat((window.viewer.debug && window.viewer.debug.events) || [], window.viewer.events).sort((a, b) => parseFloat(a) - parseFloat(b))");
                console.error(events.slice(-30).join('\n'));
            } catch (e2) { /* the page is gone */ }
        }
    } finally {
        for (const f of cleanup) {
            try { f(); } catch (e) { /* ignore */ }
            await sleep(300); // let Chrome and the viewer exit before their folders go
        }
    }
    process.exit(failed ? 1 : 0);
}

if (require.main === module) {
    main();
}

module.exports = { Page, startAndWait };
