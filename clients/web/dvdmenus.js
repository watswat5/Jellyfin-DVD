/*
 * DVD Menus web client.
 *
 * Reference client for docs/PROTOCOL.md. The control mapping it implements (which Jellyfin
 * control means what on a disc) is laid out in docs/CONTROLS-PLAN.md.
 *
 * Two layers in one file:
 *   1. DvdMenuPlayer: a self-contained player that speaks the protocol in docs/PROTOCOL.md.
 *      It knows nothing about Jellyfin. clients/web/dev.html uses it directly, and so does the
 *      converter's test viewer (server/DvdMenus.Convert/Viewer/web/viewer.js). On a converted
 *      disc it switches to a second video element for titles that have a compressed file
 *      (state.media) and back to the menu stream when the disc leaves them.
 *   2. Jellyfin glue (bottom of the file): adds a "DVD menu" button to item pages in the
 *      Jellyfin web client. The official Android and iOS apps load that same web client,
 *      so this covers them too.
 *
 * A native client (Android TV) replaces layer 1 with its own player and input handling
 * but keeps the protocol; see clients/androidtv/README.md.
 */
(function () {
    'use strict';

    if (window.DvdMenus) {
        return; // already loaded
    }

    var PROTOCOL = 1;
    var STATE_APPLY_TIMEOUT_MS = 4000; // show menu buttons even if we cannot tell where playback is
    var POSITION_INTERVAL_MS = 1000;   // how often a playing compressed title reports its position

    // ------------------------------------------------------------------ helpers

    function el(tag, className, text) {
        var node = document.createElement(tag);
        if (className) { node.className = className; }
        if (text) { node.textContent = text; }
        return node;
    }

    function loadScript(url) {
        return new Promise(function (resolve, reject) {
            var s = document.createElement('script');
            s.src = url;
            s.onload = resolve;
            s.onerror = function () { reject(new Error('Could not load ' + url)); };
            document.head.appendChild(s);
        });
    }

    /** 83000 -> "1:23", 3723000 -> "1:02:03". */
    function formatTime(ms) {
        var total = Math.max(0, Math.floor(ms / 1000));
        var h = Math.floor(total / 3600);
        var m = Math.floor((total % 3600) / 60);
        var sec = total % 60;
        var two = function (n) { return (n < 10 ? '0' : '') + n; };
        return h ? (h + ':' + two(m) + ':' + two(sec)) : (m + ':' + two(sec));
    }

    /** "fr" -> "French" in the viewer's own language, where the browser can do that. */
    function languageName(code, fallback) {
        if (!code) { return fallback; }
        try {
            var name = new Intl.DisplayNames([navigator.language || 'en'], { type: 'language' }).of(code);
            if (name && name !== code) { return name.charAt(0).toUpperCase() + name.slice(1); }
        } catch (e) { /* older browsers */ }
        return code.toUpperCase();
    }

    function injectStyles() {
        if (document.getElementById('dvdmenus-style')) { return; }
        var style = el('style');
        style.id = 'dvdmenus-style';
        style.textContent = [
            // A disc-only item: Jellyfin's own Play would stream the raw image without menus.
            '.dvdm-disc-only .btnPlay{display:none!important}',
            // ... and its audio and subtitle pickers would only apply to that Play: the disc's own
            // tracks are listed instead, chosen in the player or the disc's menus.
            '.dvdm-disc-page .selectAudioContainer,.dvdm-disc-page .selectSubtitlesContainer{display:none!important}',
            '.dvdm-tracks{display:none;margin:.2em .5em .4em;font-size:.9em;opacity:.85;line-height:1.5}',
            '.dvdm-disc-page .dvdm-tracks{display:block}',
            '.dvdm-tracks b{font-weight:600;margin-right:.4em}',
            // Compressing from the item page (administrators).
            '.dvdm-compress-open{font:inherit;color:inherit;background:none;border:1px solid rgba(255,255,255,.25);',
            'border-radius:4px;padding:.15em .5em;cursor:pointer;display:inline-flex;align-items:center;gap:.25em}',
            '.dvdm-compress-open .material-icons{font-size:1.1em}',
            '.dvdm-compress{margin:0 0 1em;font-size:.9em;line-height:1.45}',
            '.dvdm-compress-box{padding:.7em .9em;max-width:44em;box-sizing:border-box;',
            'border:1px solid rgba(255,255,255,.18);border-radius:6px;background:rgba(255,255,255,.05)}',
            '.dvdm-compress p{margin:.2em 0 .5em}',
            '.dvdm-compress label{display:flex;gap:.5em;align-items:flex-start;margin:.4em 0 .6em;cursor:pointer}',
            '.dvdm-compress input{margin-top:.25em}',
            '.dvdm-compress-buttons{display:flex;gap:.5em;flex-wrap:wrap;margin-top:.4em}',
            '.dvdm-compress-buttons button{font:inherit;color:inherit;border:1px solid rgba(255,255,255,.3);',
            'border-radius:4px;padding:.3em .9em;cursor:pointer;background:rgba(255,255,255,.08)}',
            '.dvdm-compress-buttons button.dvdm-primary{background:#00a4dc;border-color:#00a4dc;color:#fff}',
            '.dvdm-compress-bar{height:6px;border-radius:3px;background:rgba(255,255,255,.15);overflow:hidden;margin:.5em 0}',
            '.dvdm-compress-bar div{height:100%;background:#00a4dc;transition:width .5s}',
            '.dvdm-compress-note{opacity:.75}',
            '.dvdm-compress-warn{color:#f6b26b}',
            '.dvdm-root{position:fixed;inset:0;z-index:100000;background:#000;color:#fff;font-family:inherit;',
            'user-select:none;-webkit-user-select:none;touch-action:manipulation;outline:none;',
            '-webkit-tap-highlight-color:transparent}',
            '.dvdm-root.dvdm-embedded{position:absolute;z-index:auto}',
            '.dvdm-video{position:absolute;inset:0;width:100%;height:100%;object-fit:contain;background:#000}',
            '.dvdm-video.dvdm-off{visibility:hidden}',
            '.dvdm-layer{position:absolute;pointer-events:none}',
            '.dvdm-btn{position:absolute;box-sizing:border-box;border:2px solid transparent;border-radius:4px;',
            'pointer-events:auto;cursor:pointer;background:transparent;padding:0;margin:0}',
            '.dvdm-btn.dvdm-on{border-color:#fff;box-shadow:0 0 0 2px rgba(0,164,220,.95),0 0 14px rgba(0,164,220,.8);',
            'background:rgba(0,164,220,.14)}',
            '.dvdm-bar,.dvdm-bottom{position:absolute;left:0;right:0;transition:opacity .25s}',
            '.dvdm-bar{top:0;display:flex;gap:.4em;align-items:center;padding:.6em .8em;',
            'padding-top:calc(.6em + env(safe-area-inset-top));',
            'background:linear-gradient(rgba(0,0,0,.75),rgba(0,0,0,0))}',
            '.dvdm-bottom{bottom:0;padding:1.6em .8em .7em;padding-bottom:calc(.7em + env(safe-area-inset-bottom));',
            'background:linear-gradient(rgba(0,0,0,0),rgba(0,0,0,.8))}',
            '.dvdm-hidden{opacity:0;pointer-events:none}',
            '.dvdm-root button.dvdm-c{font:inherit;color:#fff;background:rgba(255,255,255,.14);border:0;',
            'border-radius:1.4em;padding:.55em 1em;min-width:2.8em;cursor:pointer;white-space:nowrap}',
            '.dvdm-root button.dvdm-c:active{background:rgba(255,255,255,.3)}',
            '.dvdm-root button.dvdm-c:focus-visible{outline:2px solid #00a4dc;outline-offset:2px}',
            '.dvdm-spacer{flex:1}',
            '.dvdm-seekrow{display:flex;align-items:center;gap:.7em;margin-bottom:.6em}',
            '.dvdm-time{font-variant-numeric:tabular-nums;font-size:.9em;min-width:3.2em;text-align:center;',
            'text-shadow:0 1px 2px #000}',
            '.dvdm-track{position:relative;flex:1;height:1.8em;display:flex;align-items:center}',
            '.dvdm-track input{width:100%;margin:0;accent-color:#00a4dc}',
            '.dvdm-marks{position:absolute;left:.5em;right:.5em;top:0;bottom:0;pointer-events:none}',
            '.dvdm-mark{position:absolute;top:25%;bottom:25%;width:2px;margin-left:-1px;background:rgba(255,255,255,.75)}',
            '.dvdm-buttons{display:flex;flex-wrap:wrap;gap:.4em;align-items:center}',
            '.dvdm-list{position:absolute;left:50%;top:50%;transform:translate(-50%,-50%);box-sizing:border-box;',
            'width:min(24em,calc(100% - 2em));max-height:calc(100% - 4em);overflow-y:auto;',
            'background:rgba(24,24,24,.96);border-radius:.8em;padding:.6em;box-shadow:0 .4em 2em rgba(0,0,0,.6)}',
            '.dvdm-list.dvdm-hidden{display:none}',
            '.dvdm-list h2{font-size:1em;font-weight:600;margin:.3em .6em .6em;opacity:.8}',
            '.dvdm-item{display:flex;width:100%;gap:1em;justify-content:space-between;align-items:center;',
            'font:inherit;color:#fff;background:transparent;border:0;border-radius:.5em;padding:.75em .8em;',
            'text-align:left;cursor:pointer}',
            '.dvdm-item:hover,.dvdm-item:focus{background:rgba(255,255,255,.12);outline:none}',
            '.dvdm-item[aria-checked=true]{color:#00a4dc;font-weight:600}',
            '.dvdm-item span:last-child{opacity:.7;font-variant-numeric:tabular-nums}',
            '.dvdm-msg{position:absolute;left:0;right:0;bottom:30%;text-align:center;padding:0 1em;',
            'text-shadow:0 1px 3px #000;pointer-events:none}'
        ].join('');
        document.head.appendChild(style);
    }

    // ------------------------------------------------------------------ player

    /**
     * @param {object} options
     * @param {string} options.baseUrl   URL of the DvdMenus API root, no trailing slash.
     * @param {function():object} [options.headers]  Extra headers for session creation (auth).
     * @param {function()} [options.onClose]
     * @param {HTMLElement} [options.container]  Element to play in instead of the whole window.
     * @param {boolean} [options.keys]  Listen to the keyboard (default true).
     * @param {function(string)} [options.onEvent]  Told about media switches, for debugging.
     */
    function DvdMenuPlayer(options) {
        this.baseUrl = options.baseUrl.replace(/\/+$/, '');
        this.headers = options.headers || function () { return {}; };
        this.onClose = options.onClose || function () {};
        this.session = null;
        this.state = null;        // last state from the server
        this.shown = null;        // state currently drawn
        this.playingCc = -1;      // discontinuity sequence under the playhead (hls.js only)
        this.handledFlush = -1;
        this.closed = false;
        this.hls = null;
        this.hideTimer = 0;
        this.applyTimer = 0;
        this.stateAt = 0;         // when the last state arrived, for running the clock between states
        this.pendingSeek = null;  // where the viewer asked to go, shown until the disc gets there
        this.ccTime = {};         // cc -> title time of its first frame (from the server)
        this.ccStart = {};        // cc -> player time of its first frame (from hls.js)
        this.listOpen = false;
        this.container = options.container || null;
        this.keys = options.keys !== false;
        this.onEvent = options.onEvent || function () {};
        this.media = null;        // the compressed title being played (state.media), or null
        this.mediaHls = null;
        this.mediaEnded = 0;      // generation whose end was reported
        this.mediaTimer = 0;
        this._onKey = this.onKey.bind(this);
        this._onResize = this.layout.bind(this);
    }

    DvdMenuPlayer.prototype.url = function (path) {
        return this.baseUrl + '/' + path;
    };

    /** Opens a session. `body` is host-specific: {itemId} for Jellyfin, {path} for the dev server. */
    DvdMenuPlayer.prototype.open = function (body) {
        var self = this;
        injectStyles();
        this.buildDom();
        this.message('Loading disc…');

        var headers = Object.assign({ 'Content-Type': 'application/json' }, this.headers());
        return fetch(this.url('Sessions'), { method: 'POST', headers: headers, body: JSON.stringify(body) })
            .then(function (res) {
                if (!res.ok) {
                    return res.text().then(function (t) { throw new Error(t || ('HTTP ' + res.status)); });
                }
                return res.json();
            })
            .then(function (created) {
                if (created.protocol !== PROTOCOL) {
                    throw new Error('Server speaks DVD Menus protocol ' + created.protocol + ', this client ' + PROTOCOL);
                }
                self.session = created;
                self.onState(created.state);
                self.pollState();
                return self.startVideo();
            })
            .catch(function (err) {
                self.message('Could not open the disc: ' + err.message);
                self.showBar(true);
            });
    };

    DvdMenuPlayer.prototype.buildDom = function () {
        var self = this;
        var root = this.root = el('div', 'dvdm-root' + (this.container ? ' dvdm-embedded' : ''));
        root.tabIndex = -1;

        var video = this.video = el('video', 'dvdm-video');
        video.playsInline = true;
        video.setAttribute('playsinline', '');
        video.autoplay = true;
        root.appendChild(video);

        // Compressed titles play here, so going back to the menu stream needs no reload.
        var mediaVideo = this.mediaVideo = el('video', 'dvdm-video dvdm-media dvdm-off');
        mediaVideo.playsInline = true;
        mediaVideo.setAttribute('playsinline', '');
        root.appendChild(mediaVideo);

        this.layer = el('div', 'dvdm-layer');
        root.appendChild(this.layer);

        this.msg = el('div', 'dvdm-msg');
        root.appendChild(this.msg);

        function button(parent, label, title, handler) {
            var b = el('button', 'dvdm-c', label);
            b.type = 'button';
            b.title = title;
            b.setAttribute('aria-label', title);
            b.addEventListener('click', function (e) {
                e.stopPropagation();
                root.focus(); // keys go back to the player, not to this button
                handler();
                self.showBar();
            });
            parent.appendChild(b);
            return b;
        }

        // Top bar: the disc itself.
        var bar = this.bar = el('div', 'dvdm-bar');
        button(bar, '✕', 'Close (Esc)', function () { self.close(); });
        button(bar, 'Menu', 'Disc menu (D)', function () { self.send({ action: 'menu', menu: 'root' }); });
        button(bar, 'Top menu', 'Top menu (T)', function () { self.send({ action: 'menu', menu: 'title' }); });
        root.appendChild(bar);

        // Bottom bar: the film. Shown only while a title plays; menus have nothing to seek.
        var bottom = this.bottom = el('div', 'dvdm-bottom dvdm-hidden');
        var seekRow = el('div', 'dvdm-seekrow');
        this.elapsed = el('span', 'dvdm-time', '0:00');
        var track = el('div', 'dvdm-track');
        this.marks = el('div', 'dvdm-marks');
        var range = this.range = el('input');
        range.type = 'range';
        range.min = 0;
        range.max = 1000;
        range.step = 1000;
        range.setAttribute('aria-label', 'Position');
        range.addEventListener('input', function () {
            self.dragging = true;
            self.elapsed.textContent = formatTime(Number(range.value));
            self.showBar();
        });
        range.addEventListener('change', function () {
            self.dragging = false;
            root.focus();
            self.seekTo(Number(range.value));
        });
        range.addEventListener('click', function (e) { e.stopPropagation(); });
        track.appendChild(this.marks);
        track.appendChild(range);
        this.total = el('span', 'dvdm-time', '0:00');
        seekRow.appendChild(this.elapsed);
        seekRow.appendChild(track);
        seekRow.appendChild(this.total);
        bottom.appendChild(seekRow);

        var buttons = el('div', 'dvdm-buttons');
        button(buttons, '⏮', 'Previous chapter (Page Down)', function () {
            if (self.media) { self.skipMedia(false); } else { self.send({ action: 'prev' }); }
        });
        this.pauseButton = button(buttons, '⏸', 'Pause (Space)', function () { self.togglePause(); });
        button(buttons, '⏭', 'Next chapter (Page Up)', function () {
            if (self.media) { self.skipMedia(true); } else { self.send({ action: 'next' }); }
        });
        buttons.appendChild(el('div', 'dvdm-spacer'));
        this.chapterButton = button(buttons, 'Scenes', 'Chapters (C)', function () { self.openChapters(); });
        this.audioButton = button(buttons, 'Audio', 'Audio track (A)', function () { self.openAudio(); });
        this.subtitleButton = button(buttons, 'CC', 'Subtitles (S)', function () { self.openSubtitles(); });
        button(buttons, '⛶', 'Full screen (F)', function () { self.toggleFullscreen(); });
        bottom.appendChild(buttons);
        bottom.addEventListener('click', function (e) { e.stopPropagation(); self.showBar(); });
        root.appendChild(bottom);

        // One list panel, reused for chapters, audio and subtitles.
        this.list = el('div', 'dvdm-list dvdm-hidden');
        this.list.setAttribute('role', 'menu');
        this.list.addEventListener('click', function (e) { e.stopPropagation(); });
        root.appendChild(this.list);

        // A tap on the picture (outside a button) shows the controls; in a menu it also lets
        // libdvdnav hit-test the point, which covers discs whose button boxes are odd.
        root.addEventListener('click', function (e) {
            if (self.listOpen) {
                self.closeList();
                return;
            }
            self.showBar();
            var p = self.pointToFrame(e.clientX, e.clientY);
            if (p && self.shown && self.shown.buttons.length) {
                self.send({ action: 'pointer', x: p.x, y: p.y, activate: true });
            }
        });
        root.addEventListener('mousemove', function () { self.showBar(); });

        video.addEventListener('loadedmetadata', this._onResize);
        video.addEventListener('resize', this._onResize);
        mediaVideo.addEventListener('loadedmetadata', this._onResize);
        mediaVideo.addEventListener('ended', function () { self.reportEnded(); });
        mediaVideo.addEventListener('seeked', function () { self.reportPosition(); });
        mediaVideo.addEventListener('playing', function () { if (self.media) { self.mediaReady = true; } });
        window.addEventListener('resize', this._onResize);
        // The player's own box can change size without the window doing so (an embedding
        // page's panels, a phone rotating), so watch it directly.
        if (window.ResizeObserver) {
            this._resizeObserver = new ResizeObserver(this._onResize);
            this._resizeObserver.observe(root);
        }
        if (this.keys) { window.addEventListener('keydown', this._onKey, true); }
        this.clock = setInterval(function () { self.tick(); }, 500);

        (this.container || document.body).appendChild(root);
        root.focus();
        this.showBar();
    };

    DvdMenuPlayer.prototype.startVideo = function () {
        var self = this;
        var video = this.video;
        var src = this.url(this.session.streamPath);

        function useNative() {
            // Safari / iOS: the platform plays HLS itself. We cannot see discontinuities there,
            // so state changes are applied on a short timer instead (see onState).
            video.src = src;
            return video.play().catch(function () { self.message('Tap to start'); });
        }

        if (video.canPlayType('application/vnd.apple.mpegurl') && !window.MediaSource && !window.ManagedMediaSource) {
            return useNative();
        }

        var ready = window.Hls ? Promise.resolve() : loadScript(this.url('web/hls.light.min.js'));
        return ready.then(function () {
            var Hls = window.Hls;
            if (!Hls || !Hls.isSupported()) {
                return useNative();
            }

            var hls = self.hls = new Hls({
                liveSyncDurationCount: 1,
                liveMaxLatencyDurationCount: Infinity,
                maxBufferLength: 10,
                backBufferLength: 10,
                lowLatencyMode: false,
                manifestLoadingMaxRetry: 8,
                levelLoadingMaxRetry: 8
            });

            hls.on(Hls.Events.FRAG_CHANGED, function (_e, data) {
                self.playingCc = data.frag.cc;
                self.applyState();
            });

            hls.on(Hls.Events.FRAG_BUFFERED, function (_e, data) {
                var cc = data.frag.cc;
                if (self.ccStart[cc] === undefined || data.frag.start < self.ccStart[cc]) {
                    self.ccStart[cc] = data.frag.start;
                }

                // The viewer pressed something: skip the stale tail and land on the new content.
                var state = self.state;
                if (state && state.flushCc > self.handledFlush && data.frag.cc >= state.flushCc) {
                    self.handledFlush = state.flushCc;
                    if (video.currentTime < data.frag.start) {
                        video.currentTime = data.frag.start + 0.01;
                    }
                    video.play().catch(function () {});
                }
            });

            hls.on(Hls.Events.ERROR, function (_e, data) {
                if (!data.fatal) { return; }
                if (data.type === Hls.ErrorTypes.MEDIA_ERROR) {
                    hls.recoverMediaError();
                } else if (data.type === Hls.ErrorTypes.NETWORK_ERROR && !self.closed) {
                    setTimeout(function () { if (!self.closed) { hls.startLoad(); } }, 1000);
                } else {
                    self.message('Playback error: ' + data.details);
                }
            });

            hls.loadSource(src);
            hls.attachMedia(video);
            return video.play().catch(function () { self.message('Tap to start'); });
        });
    };

    // -------------------------------------------------------------- state sync

    DvdMenuPlayer.prototype.pollState = function () {
        var self = this;
        if (this.closed || !this.session) { return; }
        var since = this.state ? this.state.seq : -1;
        fetch(this.url(this.session.statePath) + '?since=' + since + '&waitMs=5000')
            .then(function (res) {
                if (res.status === 404) { throw new Error('gone'); }
                if (!res.ok) { throw new Error('HTTP ' + res.status); }
                return res.json();
            })
            .then(function (state) {
                self.onState(state);
                self.pollState();
            })
            .catch(function (err) {
                if (self.closed) { return; }
                if (err.message === 'gone') {
                    self.message('The session ended.');
                    self.showBar(true);
                    return;
                }
                setTimeout(function () { self.pollState(); }, 1500);
            });
    };

    DvdMenuPlayer.prototype.onState = function (state) {
        var self = this;
        this.state = state;
        this.stateAt = Date.now();
        if (typeof state.ccTimeMs === 'number') { this.ccTime[state.cc] = state.ccTimeMs; }
        clearTimeout(this.applyTimer);

        if (state.error) {
            this.message(state.error);
        } else if (state.ended) {
            this.message('The disc stopped.');
            this.showBar(true);
        }

        if (state.media && (!this.media || this.media.generation !== state.media.generation)) {
            this.startMedia(state.media);
        } else if (!state.media && this.media) {
            this.stopMedia();
        }

        if (!this.applyState()) {
            // Playback has not reached this part of the stream yet (or we cannot tell).
            // Hide stale buttons now, and fall back to a timer.
            if (this.shown && this.shown.cc !== state.cc) {
                this.draw(null);
            }
            this.applyTimer = setTimeout(function () { self.applyState(true); }, STATE_APPLY_TIMEOUT_MS);
        }
    };

    /** Draws the newest state if playback has reached it. Returns true when it did. */
    DvdMenuPlayer.prototype.applyState = function (force) {
        var state = this.state;
        if (!state) { return false; }
        // A compressed title has no place in the menu stream: its state applies at once.
        var reached = force || !!state.media || (this.hls ? this.playingCc >= state.cc : false) ||
            (this.shown && this.shown.cc === state.cc);
        if (!reached) { return false; }
        clearTimeout(this.applyTimer);
        this.draw(state);
        return true;
    };

    DvdMenuPlayer.prototype.draw = function (state) {
        this.shown = state;
        var layer = this.layer;
        var self = this;
        var buttons = state ? state.buttons : [];

        // Rebuild the button elements only when the set of buttons changes. Moving the
        // highlight just toggles a class, so nothing flickers and a resting mouse pointer
        // does not get a fresh "enter" event that would fight with the keyboard.
        var key = buttons.map(function (b) { return [b.id, b.x, b.y, b.w, b.h].join(':'); }).join(';');
        if (key !== this.buttonKey) {
            this.buttonKey = key;
            while (layer.firstChild) { layer.removeChild(layer.firstChild); }
            buttons.forEach(function (b) {
                var node = el('button', 'dvdm-btn');
                node.type = 'button';
                node.setAttribute('data-id', b.id);
                node.setAttribute('aria-label', 'Menu button ' + b.id);
                node.style.left = (b.x * 100) + '%';
                node.style.top = (b.y * 100) + '%';
                node.style.width = (b.w * 100) + '%';
                node.style.height = (b.h * 100) + '%';
                node.addEventListener('click', function (e) {
                    e.stopPropagation();
                    self.send({ action: 'button', button: b.id, activate: true });
                });
                node.addEventListener('pointermove', function (e) {
                    if (e.pointerType === 'mouse' && self.shown && self.shown.highlighted !== b.id &&
                        self.hoverSent !== b.id) {
                        self.hoverSent = b.id;
                        self.send({ action: 'button', button: b.id, activate: false });
                    }
                });
                layer.appendChild(node);
            });
        }

        if (!state) { return; }
        this.hoverSent = 0;
        Array.prototype.forEach.call(layer.children, function (node) {
            node.classList.toggle('dvdm-on', Number(node.getAttribute('data-id')) === state.highlighted);
        });

        if (!state.error && !state.ended) { this.message(''); }

        // Film controls: only in a title, and each button only where the disc has a choice.
        var inTitle = state.domain === 'title';
        var chapters = state.chapters || [];
        var duration = state.durationMs || 0;
        this.seekable = inTitle && duration > 0;
        this.pauseButton.textContent = state.paused ? '▶' : '⏸';
        this.chapterButton.style.display = chapters.length > 1 ? '' : 'none';
        this.audioButton.style.display = (state.audioTracks || []).length > 1 ? '' : 'none';
        this.subtitleButton.style.display = (state.subtitles || []).length ? '' : 'none';

        var shownSubtitle = (state.subtitles || []).filter(function (t) { return t.id === state.subtitle; })[0];
        this.subtitleButton.textContent = 'CC ' + (shownSubtitle ? (shownSubtitle.lang || ('#' + shownSubtitle.id)).toUpperCase() : 'off');

        if (this.seekable) {
            this.range.max = duration;
            this.total.textContent = formatTime(duration);
            var marksKey = duration + ':' + chapters.map(function (c) { return c.startMs; }).join(',');
            if (marksKey !== this.marksKey) {
                this.marksKey = marksKey;
                while (this.marks.firstChild) { this.marks.removeChild(this.marks.firstChild); }
                chapters.slice(1).forEach(function (c) {
                    var mark = el('div', 'dvdm-mark');
                    mark.style.left = (c.startMs / duration * 100) + '%';
                    self.marks.appendChild(mark);
                });
            }
        }

        if (!inTitle && this.listOpen) { this.closeList(); }
        this.bottom.classList.toggle('dvdm-hidden', !this.seekable || this.bar.classList.contains('dvdm-hidden'));
        this.tick();
        this.layout();
    };

    /** Keeps the button layer exactly over the picture inside the letterboxed video element. */
    DvdMenuPlayer.prototype.layout = function () {
        var v = this.media ? this.mediaVideo : this.video;
        if (!v || !this.root) { return; }
        var cw = this.root.clientWidth;
        var ch = this.root.clientHeight;
        var vw = v.videoWidth || 4;
        var vh = v.videoHeight || 3;
        var scale = Math.min(cw / vw, ch / vh);
        var w = vw * scale;
        var h = vh * scale;
        this.pictureRect = { left: (cw - w) / 2, top: (ch - h) / 2, width: w, height: h };
        this.layer.style.left = this.pictureRect.left + 'px';
        this.layer.style.top = this.pictureRect.top + 'px';
        this.layer.style.width = w + 'px';
        this.layer.style.height = h + 'px';
    };

    DvdMenuPlayer.prototype.pointToFrame = function (clientX, clientY) {
        var r = this.pictureRect;
        if (!r) { return null; }
        var box = this.root.getBoundingClientRect(); // pictureRect is relative to the root
        var x = (clientX - box.left - r.left) / r.width;
        var y = (clientY - box.top - r.top) / r.height;
        return (x < 0 || x > 1 || y < 0 || y > 1) ? null : { x: x, y: y };
    };

    // ------------------------------------------------------- compressed titles

    /** File time (ms) under the playhead of the compressed title, or null. */
    DvdMenuPlayer.prototype.mediaTimeMs = function () {
        if (!this.media) { return null; }
        // Until the new stream plays, the element's time is not yet at the start position.
        if (!this.mediaReady) { return this.media.startMs; }
        return this.media.offsetMs + this.mediaVideo.currentTime * 1000;
    };

    /** The disc entered a title with a compressed file (or the server restarted its stream). */
    DvdMenuPlayer.prototype.startMedia = function (media) {
        var self = this;
        var first = !this.media;
        this.media = media;
        this.mediaReady = false;
        this.mediaEnded = 0;
        this.pendingSeek = null;
        this.onEvent((first ? 'media on: ' : 'media restart: ') + media.url + ' from ' + media.startMs + ' ms (playlist at ' + media.offsetMs + ' ms, ' + media.codec + ')');
        if (this.mediaHls) { this.mediaHls.destroy(); this.mediaHls = null; }

        var video = this.mediaVideo;
        var menuVideo = this.video;
        var src = this.url(media.url);
        var start = Math.max(0, (media.startMs - media.offsetMs) / 1000);
        video.muted = menuVideo.muted;
        video.volume = menuVideo.volume;
        menuVideo.pause();
        menuVideo.classList.add('dvdm-off');
        video.classList.remove('dvdm-off');
        this.draw(this.state);

        var Hls = window.Hls;
        if (this.hls && Hls && Hls.isSupported()) {
            var hls = this.mediaHls = new Hls({
                startPosition: start,
                maxBufferLength: 30,
                backBufferLength: 30,
                manifestLoadingMaxRetry: 8,
                levelLoadingMaxRetry: 8,
                fragLoadingMaxRetry: 8
            });
            hls.on(Hls.Events.ERROR, function (_e, data) {
                if (!data.fatal || hls !== self.mediaHls) { return; }
                if (data.type === Hls.ErrorTypes.MEDIA_ERROR) {
                    hls.recoverMediaError();
                } else if (data.type === Hls.ErrorTypes.NETWORK_ERROR && !self.closed) {
                    setTimeout(function () { if (hls === self.mediaHls) { hls.startLoad(); } }, 1000);
                } else {
                    self.message('Playback error: ' + data.details);
                }
            });
            hls.loadSource(src);
            hls.attachMedia(video);
        } else {
            video.src = src;
            video.addEventListener('loadedmetadata', function seekOnce() {
                video.removeEventListener('loadedmetadata', seekOnce);
                if (start > 0) { video.currentTime = start; }
            });
        }

        if (!this.state || !this.state.paused) {
            video.play().catch(function () { self.message('Tap to start'); });
        }

        clearInterval(this.mediaTimer);
        this.mediaTimer = setInterval(function () { self.reportPosition(); }, POSITION_INTERVAL_MS);
    };

    /** The disc left the title: back to the menu stream, which kept its place. */
    DvdMenuPlayer.prototype.stopMedia = function () {
        this.onEvent('media off');
        clearInterval(this.mediaTimer);
        this.mediaTimer = 0;
        this.media = null;
        this.pendingSeek = null;
        if (this.mediaHls) { this.mediaHls.destroy(); this.mediaHls = null; }
        var video = this.mediaVideo;
        video.pause();
        video.removeAttribute('src');
        video.load();
        video.classList.add('dvdm-off');
        this.video.classList.remove('dvdm-off');
        this.video.play().catch(function () {});
        this.layout();
    };

    DvdMenuPlayer.prototype.reportPosition = function () {
        var t = this.mediaTimeMs();
        var video = this.mediaVideo;
        if (t === null || !this.mediaReady) { return; }
        if (video.ended || (this.media.durationMs > 0 && t >= this.media.durationMs - 250 && video.paused)) {
            this.reportEnded();
            return;
        }
        this.send({ action: 'position', timeMs: Math.round(t), generation: this.media.generation });
    };

    DvdMenuPlayer.prototype.reportEnded = function () {
        if (!this.media || this.mediaEnded === this.media.generation) { return; }
        this.mediaEnded = this.media.generation;
        this.onEvent('media ended at ' + Math.round(this.mediaTimeMs()) + ' ms');
        this.send({ action: 'ended', generation: this.media.generation });
    };

    /**
     * Seeks the compressed title. Outside what its playlist has (before the start, or past what
     * the server has made of the file so far) the server restarts the stream there.
     */
    DvdMenuPlayer.prototype.seekMedia = function (fileMs) {
        var media = this.media;
        var video = this.mediaVideo;
        var target = Math.max(0, Math.min(fileMs, media.durationMs - 500));
        var made = video.seekable.length ? media.offsetMs + video.seekable.end(video.seekable.length - 1) * 1000 : media.offsetMs;
        if (target >= media.offsetMs && (target < made - 1000 || made >= media.durationMs - 1000)) {
            this.mediaVideo.currentTime = (target - media.offsetMs) / 1000;
            this.send({ action: 'position', timeMs: Math.round(target), generation: media.generation });
        } else {
            this.pendingSeek = target;
            this.seekAt = Date.now();
            this.seekFlushBase = Infinity;
            this.send({ action: 'seek', timeMs: Math.round(target) });
        }
        this.tick();
    };

    /** Chapter skip inside a compressed title, from the file's chapter list. */
    DvdMenuPlayer.prototype.skipMedia = function (forward) {
        var t = this.mediaTimeMs();
        var starts = ((this.state && this.state.chapters) || []).map(function (c) { return c.startMs; });
        var target = null;
        starts.forEach(function (s) {
            if (forward && s > t + 1000 && target === null) { target = s; }
            if (!forward && s < t - 3000) { target = s; }
        });
        if (target === null && !forward) { target = 0; }
        if (target !== null) { this.seekMedia(target); }
    };

    DvdMenuPlayer.prototype.activeVideo = function () {
        return this.media ? this.mediaVideo : this.video;
    };

    // ------------------------------------------------------------------- input

    DvdMenuPlayer.prototype.send = function (input) {
        if (!this.session || this.closed) { return; }
        fetch(this.url(this.session.inputPath), {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(input)
        }).catch(function () {});
    };

    DvdMenuPlayer.prototype.togglePause = function () {
        var paused = this.state && this.state.paused;
        if (paused) {
            this.send({ action: 'play' });
            this.activeVideo().play().catch(function () {});
        } else {
            this.send({ action: 'pause' });
            this.activeVideo().pause();
        }
    };

    // ------------------------------------------------------------ time and seeking

    /**
     * Where the picture on screen is in the title, in milliseconds.
     *
     * Exact when the player can tell which stretch (cc) is on screen: the server gives the
     * title time at which each stretch starts, and the video element says how far into the
     * stretch playback is. Otherwise an estimate from the server's reading position, which
     * runs a little ahead of the screen.
     */
    DvdMenuPlayer.prototype.currentTimeMs = function () {
        var state = this.state;
        if (!state || state.domain !== 'title') { return null; }

        if (this.media) {
            if (this.pendingSeek !== null && Date.now() - this.seekAt < 6000) { return this.pendingSeek; }
            return Math.max(0, Math.min(this.mediaTimeMs(), this.media.durationMs));
        }

        if (this.pendingSeek !== null) {
            var arrived = state.flushCc > this.seekFlushBase && this.playingCc >= state.flushCc;
            if (!arrived && Date.now() - this.seekAt < 6000) { return this.pendingSeek; }
            this.pendingSeek = null;
        }

        var t;
        var cc = this.playingCc;
        if (this.hls && this.ccTime[cc] !== undefined && this.ccStart[cc] !== undefined) {
            t = this.ccTime[cc] + (this.video.currentTime - this.ccStart[cc]) * 1000;
        } else {
            t = state.timeMs - 1500;
            if (!state.paused && !state.still) { t += Date.now() - this.stateAt; }
        }

        return Math.max(0, Math.min(t, state.durationMs || t));
    };

    /** Runs twice a second: moves the clock and the seek bar. */
    DvdMenuPlayer.prototype.tick = function () {
        if (!this.seekable || this.dragging) { return; }
        var t = this.currentTimeMs();
        if (t === null) { return; }
        this.elapsed.textContent = formatTime(t);
        this.range.value = t;
    };

    DvdMenuPlayer.prototype.seekTo = function (timeMs) {
        var state = this.state;
        if (!state || !this.seekable) { return; }
        if (this.media) {
            this.seekMedia(timeMs);
            return;
        }
        // Stop a little short of the end so "seek to the end" still shows something.
        var target = Math.max(0, Math.min(timeMs, state.durationMs - 2000));
        this.pendingSeek = target;
        this.seekAt = Date.now();
        this.seekFlushBase = state.flushCc;
        this.send({ action: 'seek', timeMs: Math.round(target) });
        this.tick();
    };

    DvdMenuPlayer.prototype.seekBy = function (deltaMs) {
        var t = this.currentTimeMs();
        if (t !== null) {
            this.seekTo(t + deltaMs);
            this.showBar();
        }
    };

    // ------------------------------------------------------------------- lists

    /**
     * Shows a list to pick from. `items` are {label, detail, value, current}; `onPick` gets the value.
     */
    DvdMenuPlayer.prototype.openList = function (title, items, onPick) {
        var self = this;
        var list = this.list;
        while (list.firstChild) { list.removeChild(list.firstChild); }
        list.appendChild(el('h2', null, title));

        var focus = null;
        items.forEach(function (item) {
            var b = el('button', 'dvdm-item');
            b.type = 'button';
            b.setAttribute('role', 'menuitemradio');
            b.setAttribute('aria-checked', item.current ? 'true' : 'false');
            b.appendChild(el('span', null, item.label));
            b.appendChild(el('span', null, item.detail || ''));
            b.addEventListener('click', function (e) {
                e.stopPropagation();
                self.closeList();
                onPick(item.value);
            });
            list.appendChild(b);
            if (item.current) { focus = b; }
        });

        list.classList.remove('dvdm-hidden');
        this.listOpen = true;
        this.showBar(true);
        (focus || list.querySelector('.dvdm-item')).focus();
    };

    DvdMenuPlayer.prototype.closeList = function () {
        this.listOpen = false;
        this.list.classList.add('dvdm-hidden');
        this.root.focus();
        this.showBar();
    };

    DvdMenuPlayer.prototype.openChapters = function () {
        var self = this;
        var state = this.state;
        var chapters = (state && state.chapters) || [];
        if (chapters.length < 2 || state.domain !== 'title') { return; }
        this.openList('Scenes', chapters.map(function (c) {
            return { label: 'Chapter ' + c.number, detail: formatTime(c.startMs), value: c.number, current: c.number === state.chapter };
        }), function (number) {
            if (self.media) {
                self.seekMedia(chapters[number - 1].startMs);
                return;
            }
            self.pendingSeek = chapters[number - 1].startMs;
            self.seekAt = Date.now();
            self.seekFlushBase = state.flushCc;
            self.send({ action: 'chapter', number: number });
        });
    };

    DvdMenuPlayer.prototype.openAudio = function () {
        var self = this;
        var state = this.state;
        var tracks = (state && state.audioTracks) || [];
        if (tracks.length < 2) { return; }
        this.openList('Audio', tracks.map(function (t) {
            var layout = { 1: 'Mono', 2: 'Stereo', 6: '5.1', 7: '6.1', 8: '7.1' }[t.channels] || '';
            return {
                label: languageName(t.lang, 'Track ' + t.id),
                detail: [(t.format || '').toUpperCase(), layout].filter(Boolean).join(' '),
                value: t.id,
                current: t.id === state.audio
            };
        }), function (id) { self.send({ action: 'audio', stream: id }); });
    };

    DvdMenuPlayer.prototype.openSubtitles = function () {
        var self = this;
        var state = this.state;
        var tracks = (state && state.subtitles) || [];
        if (!tracks.length) { return; }
        var items = [{ label: 'Off', value: 0, current: state.subtitle === 0 }].concat(tracks.map(function (t) {
            return { label: languageName(t.lang, 'Track ' + t.id), value: t.id, current: t.id === state.subtitle };
        }));
        this.openList('Subtitles', items, function (id) { self.send({ action: 'subtitle', stream: id }); });
    };

    // -------------------------------------------------------------------- keys

    DvdMenuPlayer.prototype.toggleFullscreen = function () {
        try {
            if (document.fullscreenElement) {
                document.exitFullscreen();
            } else if (this.root.requestFullscreen) {
                this.root.requestFullscreen();
            }
        } catch (e) { /* not allowed here (some embedded browsers) */ }
    };

    DvdMenuPlayer.prototype.changeVolume = function (delta) {
        var v = this.activeVideo();
        var volume = Math.max(0, Math.min(1, Math.round((v.volume + delta) * 10) / 10));
        [this.video, this.mediaVideo].forEach(function (x) { x.muted = false; x.volume = volume; });
        this.flash('Volume ' + Math.round(volume * 100) + '%');
    };

    DvdMenuPlayer.prototype.toggleMute = function () {
        var muted = !this.activeVideo().muted;
        [this.video, this.mediaVideo].forEach(function (x) { x.muted = muted; });
        this.flash(muted ? 'Muted' : 'Sound on');
    };

    /**
     * Keys follow Jellyfin's web player while the film plays (space/K pause, left/right or J/L
     * step, up/down volume, F full screen, M mute, Page Up/Down chapters, Home start). While a
     * disc menu is on screen the arrows and Enter belong to the disc, as on a DVD remote.
     */
    DvdMenuPlayer.prototype.onKey = function (e) {
        if (e.ctrlKey || e.altKey || e.metaKey) { return; }
        var key = e.key.length === 1 ? e.key.toLowerCase() : e.key;
        var handled = true;

        if (this.listOpen) {
            var items = Array.prototype.slice.call(this.list.querySelectorAll('.dvdm-item'));
            var at = items.indexOf(document.activeElement);
            if (key === 'ArrowDown') {
                items[Math.min(items.length - 1, at + 1)].focus();
            } else if (key === 'ArrowUp') {
                items[Math.max(0, at - 1)].focus();
            } else if (key === 'Escape' || key === 'Backspace' || key === 'BrowserBack' || key === 'GoBack') {
                this.closeList();
            } else if (key === 'Enter' || key === ' ') {
                return; // let the focused item take it
            }
            e.preventDefault();
            e.stopImmediatePropagation();
            return;
        }

        // A control reached with Tab keeps its own Enter/Space.
        var focused = document.activeElement;
        if ((key === 'Enter' || key === ' ') && focused && focused.classList && focused.classList.contains('dvdm-c')) {
            return;
        }

        var inMenu = this.shown && this.shown.buttons.length > 0;
        var disc = { ArrowUp: 'up', ArrowDown: 'down', ArrowLeft: 'left', ArrowRight: 'right', Enter: 'ok', ' ': 'ok' };

        if (key === 'Escape' || key === 'BrowserBack' || key === 'GoBack') {
            this.close();
        } else if (key === 'Backspace') {
            this.send({ action: 'back' });
        } else if (key === 'd') {
            this.send({ action: 'menu', menu: 'root' });
        } else if (key === 't') {
            this.send({ action: 'menu', menu: 'title' });
        } else if (key === 'c') {
            this.openChapters();
        } else if (key === 'a') {
            this.openAudio();
        } else if (key === 's' || key === 'Subtitle') {
            this.openSubtitles();
        } else if (key === 'f') {
            this.toggleFullscreen();
        } else if (key === 'm') {
            this.toggleMute();
        } else if (key === 'PageUp' || key === 'MediaTrackNext') {
            if (this.media) { this.skipMedia(true); } else { this.send({ action: 'next' }); }
        } else if (key === 'PageDown' || key === 'MediaTrackPrevious') {
            if (this.media) { this.skipMedia(false); } else { this.send({ action: 'prev' }); }
        } else if (inMenu && disc[key]) {
            this.send({ action: disc[key] });
        } else if (key === ' ' || key === 'k' || key === 'MediaPlayPause') {
            this.togglePause();
            this.showBar();
        } else if (key === 'ArrowLeft' || key === 'j' || key === 'MediaRewind') {
            this.seekBy(-10000);
        } else if (key === 'ArrowRight' || key === 'l' || key === 'MediaFastForward') {
            this.seekBy(30000);
        } else if (key === 'ArrowUp') {
            this.changeVolume(0.1);
        } else if (key === 'ArrowDown') {
            this.changeVolume(-0.1);
        } else if (key === 'Home') {
            this.seekTo(0);
        } else if (key === 'Enter') {
            this.showBar();
        } else {
            handled = false;
        }

        if (handled) {
            // Keep the Jellyfin web client underneath from reacting to the same key.
            e.preventDefault();
            e.stopImmediatePropagation();
        }
    };

    // ---------------------------------------------------------------- chrome

    DvdMenuPlayer.prototype.showBar = function (sticky) {
        var self = this;
        this.bar.classList.remove('dvdm-hidden');
        this.bottom.classList.toggle('dvdm-hidden', !this.seekable);
        clearTimeout(this.hideTimer);
        if (!sticky && !this.listOpen) {
            this.hideTimer = setTimeout(function () {
                if (self.listOpen || (self.state && self.state.paused)) { return; }
                self.bar.classList.add('dvdm-hidden');
                self.bottom.classList.add('dvdm-hidden');
            }, 3500);
        }
    };

    DvdMenuPlayer.prototype.message = function (text) {
        clearTimeout(this.flashTimer);
        this.sticky = text || '';
        if (this.msg) { this.msg.textContent = this.sticky; }
    };

    /** A short note (volume, mute) that gives way to any standing message. */
    DvdMenuPlayer.prototype.flash = function (text) {
        var self = this;
        clearTimeout(this.flashTimer);
        this.msg.textContent = text;
        this.flashTimer = setTimeout(function () { self.msg.textContent = self.sticky || ''; }, 1200);
    };

    DvdMenuPlayer.prototype.close = function () {
        if (this.closed) { return; }
        this.closed = true;
        clearTimeout(this.hideTimer);
        clearTimeout(this.applyTimer);
        clearTimeout(this.flashTimer);
        clearInterval(this.clock);
        clearInterval(this.mediaTimer);
        if (document.fullscreenElement === this.root) { try { document.exitFullscreen(); } catch (e) { /* ignore */ } }
        window.removeEventListener('keydown', this._onKey, true);
        window.removeEventListener('resize', this._onResize);
        if (this._resizeObserver) { this._resizeObserver.disconnect(); this._resizeObserver = null; }
        if (this.hls) { this.hls.destroy(); }
        if (this.mediaHls) { this.mediaHls.destroy(); }
        [this.video, this.mediaVideo].forEach(function (v) {
            if (!v) { return; }
            v.pause();
            v.removeAttribute('src');
            v.load();
        });
        if (this.session) {
            fetch(this.url('Sessions/' + this.session.sessionId), { method: 'DELETE', keepalive: true })
                .catch(function () {});
        }
        if (this.root && this.root.parentNode) { this.root.parentNode.removeChild(this.root); }
        this.onClose();
    };

    window.DvdMenus = { DvdMenuPlayer: DvdMenuPlayer, protocol: PROTOCOL };

    // ------------------------------------------------------------ Jellyfin glue
    //
    // Runs only inside the Jellyfin web client (window.ApiClient exists). It watches for the
    // item page, asks the plugin whether the item is a DVD, and adds one button.

    var BUTTON_CLASS = 'dvdmBtnPlayMenus';
    var support = {}; // itemId -> Promise<boolean>
    var refetched = {}; // itemId -> when its answer was last dropped because Jellyfin knew more
    var active = null;

    function apiClient() {
        return window.ApiClient || null;
    }

    function authHeaders() {
        var client = apiClient();
        var token = client && client.accessToken && client.accessToken();
        return token ? { Authorization: 'MediaBrowser Token="' + token + '"' } : {};
    }

    function baseUrl() {
        return apiClient().getUrl('DvdMenus');
    }

    function currentItemId() {
        var match = /[?&]id=([0-9a-fA-F-]{32,36})/.exec(window.location.hash || window.location.search || '');
        return match ? match[1] : null;
    }

    /** The plugin's answer for an item: { playable, compressed, versions: [{ itemId, name, compressed, codec, sizeBytes }] }. */
    function itemInfo(itemId) {
        if (!support[itemId]) {
            support[itemId] = fetch(baseUrl() + '/Items/' + itemId, { headers: authHeaders() })
                .then(function (res) { return res.ok ? res.json() : { playable: false }; })
                .catch(function () { delete support[itemId]; return { playable: false }; });
        }
        return support[itemId];
    }

    function formatSize(bytes) {
        if (!bytes) { return ''; }
        return bytes >= 1e9 ? (bytes / 1e9).toFixed(1) + ' GB' : Math.round(bytes / 1e6) + ' MB';
    }

    /** "Compressed · AV1 · 862 MB" or "Original disc · 6.7 GB". */
    function describeVersion(v) {
        var parts = [v.compressed ? 'Compressed' : 'Original disc'];
        if (v.compressed && v.codec) { parts.push(v.codec.toUpperCase()); }
        if (v.sizeBytes) { parts.push(formatSize(v.sizeBytes)); }
        return parts.join(' \u00b7 ');
    }

    function sameId(a, b) {
        return !!a && !!b && a.replace(/-/g, '').toLowerCase() === b.replace(/-/g, '').toLowerCase();
    }

    /**
     * The line beside the buttons: which copy of the disc the DVD button plays ("DVD · Compressed ·
     * AV1 · 651 MB"). When the library has the same disc more than once, Jellyfin's own version
     * picker (relabelled) chooses the copy; where Jellyfin shows none, the line has its own.
     */
    function versionLine(container, itemId, info, button) {
        var line = el('div', 'dvdm-version');
        line.setAttribute('data-item', itemId);
        line.style.cssText = 'margin:.3em .5em;font-size:.9em;opacity:.85;display:inline-flex;align-items:center;gap:.4em;flex-wrap:wrap';
        var icon = el('span', 'material-icons', 'album');
        icon.style.fontSize = '1.2em';
        line.appendChild(icon);
        var label = el('span', 'dvdm-version-label');
        line.appendChild(label);

        var versions = info.versions && info.versions.length ? info.versions : [{
            itemId: itemId, compressed: !!info.compressed, codec: null, sizeBytes: 0
        }];
        line._dvdm = { versions: versions, button: button, label: label, select: null };

        if (versions.length > 1) {
            var select = el('select', 'dvdm-version-select');
            select.style.cssText = 'font:inherit;color:inherit;background:rgba(255,255,255,.08);border:1px solid rgba(255,255,255,.25);border-radius:4px;padding:.2em .4em';
            versions.forEach(function (v) {
                var option = el('option', null, describeVersion(v));
                option.value = v.itemId;
                option.style.color = '#000';
                if (sameId(v.itemId, itemId)) { option.selected = true; }
                select.appendChild(option);
            });
            select.addEventListener('change', function () { refreshVersionLine(line); });
            line._dvdm.select = select;
            line.appendChild(select);
        }

        var tracks = el('div', 'dvdm-tracks');
        line._dvdm.tracks = tracks;

        container.parentNode.insertBefore(line, container.nextSibling);
        container.parentNode.insertBefore(tracks, line.nextSibling);
        refreshVersionLine(line);
    }

    /** Keeps the line, the button and Jellyfin's version picker in step. Safe to call often. */
    function refreshVersionLine(line) {
        var d = line && line._dvdm;
        if (!d) { return; }
        var selectedId = d.versions[0].itemId;
        var jf = document.querySelector('.itemDetailPage:not(.hide) .selectSource');
        var jfShown = jf && jf.options.length > 1 && !jf.closest('.hide');

        // Jellyfin offers a copy the plugin's answer does not know (the library was scanned
        // since that answer was fetched): drop the answer and let the page be decorated afresh.
        // Once per half minute at most, in case Jellyfin keeps listing a copy that has gone.
        var itemId = line.getAttribute('data-item');
        if (jfShown && !(refetched[itemId] > Date.now() - 30000) && Array.prototype.some.call(jf.options, function (option) {
            return !d.versions.some(function (v) { return sameId(option.value, v.itemId); });
        })) {
            refetched[itemId] = Date.now();
            delete support[itemId];
            if (d.button.parentNode) { d.button.remove(); }
            if (d.tracks) { d.tracks.remove(); }
            var compress = line.closest('.itemDetailPage') && line.closest('.itemDetailPage').querySelector('.dvdm-compress');
            if (compress) { compress.remove(); }
            line.remove();
            setTimeout(decoratePage, 0);
            return;
        }

        if (d.select) {
            if (jfShown) {
                // One picker on the page: Jellyfin's, with names that say what each copy is.
                Array.prototype.forEach.call(jf.options, function (option) {
                    d.versions.forEach(function (v) {
                        var text = describeVersion(v);
                        if (sameId(option.value, v.itemId) && option.textContent !== text) { option.textContent = text; }
                    });
                });
                if (!jf._dvdmListening) {
                    jf._dvdmListening = true;
                    jf.addEventListener('change', function () { refreshVersionLine(line); });
                }
                d.select.style.display = 'none';
                selectedId = jf.value || selectedId;
            } else {
                d.select.style.display = '';
                selectedId = d.select.value || selectedId;
            }
        }

        var chosen = d.versions.filter(function (v) { return sameId(v.itemId, selectedId); })[0] || d.versions[0];
        var text = 'DVD \u00b7 ' + describeVersion(chosen);
        if (d.label.textContent !== text) { d.label.textContent = text; }
        d.button.setAttribute('data-play', chosen.itemId);
        showTracks(d.tracks, chosen);
    }

    /** "Audio  English (AC-3 5.1), French (AC-3 2.0)" and "Subtitles  English, Spanish", from the disc. */
    function showTracks(box, version) {
        if (!box) { return; }
        var key = JSON.stringify([version.audio, version.subtitles]);
        if (box._dvdmKey === key) { return; }
        box._dvdmKey = key;
        box.textContent = '';
        [['Audio', version.audio], ['Subtitles', version.subtitles]].forEach(function (row) {
            var names = row[1] || [];
            if (row[0] === 'Audio' && !names.length) { return; }
            var div = el('div');
            div.appendChild(el('b', null, row[0]));
            div.appendChild(document.createTextNode(names.length ? names.join(', ') : 'None'));
            box.appendChild(div);
        });
    }

    // ------------------------------------------------------------ compressing (administrators)

    function minutes(seconds) {
        if (seconds == null) { return ''; }
        if (seconds < 90) { return 'under 2 min'; }
        var m = Math.round(seconds / 60);
        return m < 90 ? m + ' min' : (m / 60).toFixed(1) + ' h';
    }

    /**
     * The "Compress" button on the line and its panel: what compressing does, the option to delete
     * the ISO afterwards, and then the job's progress, polled while it runs.
     */
    function compressControls(line, info) {
        var offer = info.compress;
        if (!offer) { return; }
        var original = (info.versions || []).filter(function (v) { return sameId(v.itemId, offer.itemId); })[0] || {};
        var panel = el('div', 'dvdm-compress');
        panel.setAttribute('data-item', line.getAttribute('data-item'));
        panel.style.display = 'none';
        // Below the row of buttons (a non-wrapping flex row on wide screens), at the top of the
        // details beside the poster; just below the row where the page has no such section.
        var page = line.closest('.itemDetailPage');
        var section = page && page.querySelector('.detailPagePrimaryContent .detailSection');
        if (section) {
            section.insertBefore(panel, section.firstChild);
        } else {
            var ribbon = line.closest('.detailRibbon') || line;
            ribbon.parentNode.insertBefore(panel, ribbon.nextSibling);
        }

        var open = el('button', 'dvdm-compress-open');
        open.type = 'button';
        open.appendChild(el('span', 'material-icons', 'compress'));
        open.appendChild(document.createTextNode('Compress'));
        open.addEventListener('click', function () {
            if (panel.style.display === 'none') { showOffer(); } else { panel.style.display = 'none'; }
        });
        line.appendChild(open);

        var url = baseUrl() + '/Compress';
        var timer = 0;

        function button(text, primary, onClick) {
            var b = el('button', primary ? 'dvdm-primary' : null, text);
            b.type = 'button';
            b.addEventListener('click', onClick);
            return b;
        }

        function show(children) {
            panel.textContent = '';
            var box = el('div', 'dvdm-compress-box');
            children.forEach(function (c) { if (c) { box.appendChild(c); } });
            panel.appendChild(box);
            panel.style.display = '';
        }

        function showOffer(error) {
            var name = original.name ? original.name + '.iso' : 'the ISO';
            var intro = el('p', null, 'Makes a compressed copy of this disc that plays the same, menus included. ' +
                'Every title is re-encoded as AV1, usually to about a seventh of the size. It runs on the server and takes a while, ' +
                'often longer than the disc plays. The copy goes in a folder named "' + offer.folder + '" next to the disc ' +
                'and shows up as another version of this title.');
            if (!offer.available) {
                show([el('b', null, 'Compress this disc'), intro,
                    el('p', 'dvdm-compress-warn', offer.reason || 'Not available.'),
                    buttons([button('Close', false, function () { panel.style.display = 'none'; })])]);
                return;
            }
            var label = el('label');
            var box = el('input');
            box.type = 'checkbox';
            label.appendChild(box);
            label.appendChild(el('span', null, 'Delete the original (' + name + (original.sizeBytes ? ', ' + formatSize(original.sizeBytes) : '') +
                ') once the compressed copy has been checked. This cannot be undone.'));
            show([el('b', null, 'Compress this disc'), intro, label,
                error ? el('p', 'dvdm-compress-warn', error) : null,
                buttons([
                    button('Start', true, function () { start(box.checked); }),
                    button('Cancel', false, function () { panel.style.display = 'none'; })
                ])]);
        }

        function buttons(list) {
            var row = el('div', 'dvdm-compress-buttons');
            list.forEach(function (b) { row.appendChild(b); });
            return row;
        }

        function start(deleteOriginal) {
            fetch(url, {
                method: 'POST',
                headers: Object.assign({ 'Content-Type': 'application/json' }, authHeaders()),
                body: JSON.stringify({ itemId: offer.itemId, deleteOriginal: deleteOriginal })
            }).then(function (res) {
                return res.json().catch(function () { return {}; }).then(function (body) {
                    if (!res.ok) { throw new Error(body.detail || body.title || ('HTTP ' + res.status)); }
                    showJob(body);
                });
            }).catch(function (e) { showOffer('Could not start: ' + e.message); });
        }

        function stop() {
            fetch(url + '/' + offer.itemId, { method: 'DELETE', headers: authHeaders() }).then(poll).catch(function () {});
        }

        function dismiss() {
            fetch(url + '/' + offer.itemId, { method: 'DELETE', headers: authHeaders() }).catch(function () {});
            offer.job = null;
            panel.style.display = 'none';
            open.style.display = offer.available ? '' : 'none';
        }

        function poll() {
            clearTimeout(timer);
            if (!panel.isConnected) { return; }
            fetch(url + '/' + offer.itemId, { headers: authHeaders() })
                .then(function (res) { return res.ok ? res.json() : null; })
                .then(function (job) { if (job) { showJob(job); } else { timer = setTimeout(poll, 10000); } })
                .catch(function () { timer = setTimeout(poll, 10000); });
        }

        function showJob(job) {
            offer.job = job;
            var running = job.state === 'queued' || job.state === 'running';
            open.style.display = 'none';
            if (running) {
                var bar = el('div', 'dvdm-compress-bar');
                var fill = el('div');
                fill.style.width = Math.round((job.fraction || 0) * 100) + '%';
                bar.appendChild(fill);
                var status = job.stage + (job.state === 'running' && job.stage === 'Encoding' ? ' \u00b7 ' + Math.round(job.fraction * 100) + '%' : '') +
                    (job.secondsLeft != null ? ' \u00b7 about ' + minutes(job.secondsLeft) + ' left' : '');
                show([el('b', null, 'Compressing this disc'), bar, el('div', null, status),
                    el('p', 'dvdm-compress-note', 'It carries on when you leave this page.' +
                        (job.deleteOriginal ? ' The original will be deleted once the copy has been checked.' : '')),
                    buttons([button('Stop', false, stop)])]);
                timer = setTimeout(poll, 3000);
                return;
            }
            delete support[line.getAttribute('data-item')];
            if (job.state === 'done') {
                var saved = job.sourceBytes && job.outputBytes ? formatSize(job.sourceBytes) + ' \u2192 ' + formatSize(job.outputBytes) + '. ' : '';
                show([el('b', null, 'Compressed'),
                    el('p', null, saved + 'The copy is in "' + job.folder + '". ' +
                        (job.originalDeleted ? 'The original ISO was deleted. ' : '') +
                        'The library is being scanned; reload the page in a minute to see it.'),
                    job.warnings && job.warnings.length ? el('p', 'dvdm-compress-note', job.warnings.length +
                        (job.warnings.length === 1 ? ' note' : ' notes') + ' from the converter are in the server log.') : null,
                    buttons([button('Dismiss', false, dismiss)])]);
            } else if (job.state === 'cancelled') {
                show([el('b', null, 'Compressing stopped'),
                    el('p', null, 'Starting again picks up where it stopped. The original was not touched.'),
                    buttons([button('Start again', true, function () { start(job.deleteOriginal); }), button('Dismiss', false, dismiss)])]);
            } else {
                show([el('b', null, 'Compressing failed'),
                    el('p', 'dvdm-compress-warn', job.error || 'Unknown error.'),
                    el('p', 'dvdm-compress-note', 'The original was not touched.'),
                    buttons([button('Try again', true, function () { start(job.deleteOriginal); }), button('Dismiss', false, dismiss)])]);
            }
        }

        if (offer.job) { showJob(offer.job); }
    }

    /**
     * True when every version of the item is a disc (an image, a folder, or a compressed copy,
     * which Jellyfin knows as its main film's file), so Play has nothing better to offer.
     */
    function isDiscOnly(itemId, info) {
        var client = apiClient();
        var discs = info.versions || [];
        return client.getItem(client.getCurrentUserId(), itemId)
            .then(function (item) {
                var sources = item.MediaSources && item.MediaSources.length ? item.MediaSources : [item];
                return sources.every(function (s) {
                    return s.VideoType === 'Iso' || s.VideoType === 'Dvd'
                        || discs.some(function (v) { return sameId(v.itemId, s.Id); });
                });
            })
            .catch(function () { return false; });
    }

    function play(itemId) {
        if (active) { return; }
        active = new DvdMenuPlayer({
            baseUrl: baseUrl(),
            headers: authHeaders,
            onClose: function () { active = null; }
        });
        active.open({ itemId: itemId });
    }

    function decoratePage() {
        if (!apiClient() || !/details/.test(window.location.hash)) { return; }
        var itemId = currentItemId();
        if (!itemId) { return; }

        var pages = document.querySelectorAll('.itemDetailPage:not(.hide) .mainDetailButtons');
        Array.prototype.forEach.call(pages, function (container) {
            var existing = container.querySelector('.' + BUTTON_CLASS);
            if (existing && existing.getAttribute('data-item') === itemId) {
                // Jellyfin redraws its version picker now and then; keep it labelled and in step.
                refreshVersionLine(container.parentNode && container.parentNode.querySelector('.dvdm-version'));
                return;
            }
            if (existing) { existing.remove(); }
            var oldLine = container.parentNode && container.parentNode.querySelector('.dvdm-version');
            if (oldLine) { oldLine.remove(); }
            var oldTracks = container.parentNode && container.parentNode.querySelector('.dvdm-tracks');
            if (oldTracks) { oldTracks.remove(); }
            var oldCompress = container.closest('.itemDetailPage') && container.closest('.itemDetailPage').querySelector('.dvdm-compress');
            if (oldCompress) { oldCompress.remove(); }
            container.classList.remove('dvdm-disc-only');
            var page = container.closest('.itemDetailPage');
            if (page) { page.classList.remove('dvdm-disc-page'); }

            // Placeholder first, so repeated mutations do not start repeated lookups.
            var button = el('button', 'button-flat detailButton ' + BUTTON_CLASS + ' hide');
            button.type = 'button';
            button.setAttribute('is', 'emby-button');
            button.setAttribute('data-item', itemId);
            button.title = 'Play with DVD menus';
            var content = el('div', 'detailButton-content');
            content.appendChild(el('span', 'material-icons detailButton-icon album'));
            button.appendChild(content);
            button.addEventListener('click', function () { play(button.getAttribute('data-play') || itemId); });

            var playButton = container.querySelector('.btnPlay');
            if (playButton && playButton.nextSibling) {
                container.insertBefore(button, playButton.nextSibling);
            } else {
                container.appendChild(button);
            }

            itemInfo(itemId).then(function (info) {
                // When it is not a DVD the hidden placeholder stays, so this page is not asked again.
                if (!info.playable || button.getAttribute('data-item') !== currentItemId()) { return; }
                button.classList.remove('hide');
                versionLine(container, itemId, info, button);
                compressControls(container.parentNode.querySelector('.dvdm-version'), info);
                injectStyles();
                isDiscOnly(itemId, info).then(function (only) {
                    if (only && button.getAttribute('data-item') === currentItemId()) {
                        container.classList.add('dvdm-disc-only');
                        if (page) { page.classList.add('dvdm-disc-page'); }
                    }
                });
            });
        });
    }

    function startGlue() {
        var pending = 0;
        function schedule() {
            if (pending) { return; }
            pending = setTimeout(function () { pending = 0; decoratePage(); }, 250);
        }
        new MutationObserver(schedule).observe(document.body, { childList: true, subtree: true });
        window.addEventListener('hashchange', schedule);
        schedule();
    }

    // dev.html sets window.DvdMenusStandalone to skip the glue.
    if (!window.DvdMenusStandalone) {
        if (document.body) { startGlue(); } else { document.addEventListener('DOMContentLoaded', startGlue); }
    }
})();
