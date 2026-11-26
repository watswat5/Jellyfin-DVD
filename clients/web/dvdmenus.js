/*
 * DVD Menus web client.
 *
 * Two layers in one file:
 *   1. DvdMenuPlayer: a self-contained player that speaks the protocol in docs/PROTOCOL.md.
 *      It knows nothing about Jellyfin. clients/web/dev.html uses it directly.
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

    function injectStyles() {
        if (document.getElementById('dvdmenus-style')) { return; }
        var style = el('style');
        style.id = 'dvdmenus-style';
        style.textContent = [
            '.dvdm-root{position:fixed;inset:0;z-index:100000;background:#000;color:#fff;font-family:inherit;',
            'user-select:none;-webkit-user-select:none;touch-action:manipulation;outline:none}',
            '.dvdm-video{position:absolute;inset:0;width:100%;height:100%;object-fit:contain;background:#000}',
            '.dvdm-layer{position:absolute;pointer-events:none}',
            '.dvdm-btn{position:absolute;box-sizing:border-box;border:2px solid transparent;border-radius:4px;',
            'pointer-events:auto;cursor:pointer;background:transparent;padding:0;margin:0}',
            '.dvdm-btn.dvdm-on{border-color:#fff;box-shadow:0 0 0 2px rgba(0,164,220,.95),0 0 14px rgba(0,164,220,.8);',
            'background:rgba(0,164,220,.14)}',
            '.dvdm-bar{position:absolute;left:0;right:0;top:0;display:flex;gap:.4em;align-items:center;',
            'padding:.6em .8em;padding-top:calc(.6em + env(safe-area-inset-top));',
            'background:linear-gradient(rgba(0,0,0,.75),rgba(0,0,0,0));transition:opacity .25s}',
            '.dvdm-bar.dvdm-hidden{opacity:0;pointer-events:none}',
            '.dvdm-bar button{font:inherit;color:#fff;background:rgba(255,255,255,.14);border:0;border-radius:1.4em;',
            'padding:.55em 1em;min-width:2.8em;cursor:pointer}',
            '.dvdm-bar button:active{background:rgba(255,255,255,.3)}',
            '.dvdm-spacer{flex:1}',
            '.dvdm-seek{position:absolute;left:1em;right:1em;bottom:calc(1em + env(safe-area-inset-bottom));',
            'height:1.6em;transition:opacity .25s}',
            '.dvdm-seek.dvdm-hidden{opacity:0;pointer-events:none}',
            '.dvdm-seek input{width:100%}',
            '.dvdm-msg{position:absolute;left:0;right:0;bottom:22%;text-align:center;padding:0 1em;',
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
        var root = this.root = el('div', 'dvdm-root');
        root.tabIndex = -1;

        var video = this.video = el('video', 'dvdm-video');
        video.playsInline = true;
        video.setAttribute('playsinline', '');
        video.autoplay = true;
        root.appendChild(video);

        this.layer = el('div', 'dvdm-layer');
        root.appendChild(this.layer);

        this.msg = el('div', 'dvdm-msg');
        root.appendChild(this.msg);

        var bar = this.bar = el('div', 'dvdm-bar');
        function barButton(label, title, handler) {
            var b = el('button', null, label);
            b.type = 'button';
            b.title = title;
            b.addEventListener('click', function (e) { e.stopPropagation(); handler(); self.showBar(); });
            bar.appendChild(b);
            return b;
        }
        barButton('✕', 'Close', function () { self.close(); });
        barButton('Menu', 'Disc menu', function () { self.send({ action: 'menu', menu: 'root' }); });
        barButton('Top menu', 'Title menu', function () { self.send({ action: 'menu', menu: 'title' }); });
        bar.appendChild(el('div', 'dvdm-spacer'));
        this.subtitleButton = barButton('CC', 'Subtitles', function () { self.cycleSubtitle(); });
        this.subtitleButton.style.display = 'none';
        barButton('⏮', 'Previous chapter', function () { self.send({ action: 'prev' }); });
        this.pauseButton = barButton('⏸', 'Pause', function () { self.togglePause(); });
        barButton('⏭', 'Next chapter', function () { self.send({ action: 'next' }); });
        root.appendChild(bar);

        var seek = this.seek = el('div', 'dvdm-seek dvdm-hidden');
        var range = this.range = el('input');
        range.type = 'range';
        range.min = 0;
        range.max = 1000;
        range.addEventListener('change', function () {
            self.send({ action: 'seek', fraction: range.value / 1000 });
        });
        range.addEventListener('click', function (e) { e.stopPropagation(); });
        seek.appendChild(range);
        root.appendChild(seek);

        // A tap on the picture (outside a button) shows the controls; in a menu it also lets
        // libdvdnav hit-test the point, which covers discs whose button boxes are odd.
        root.addEventListener('click', function (e) {
            self.showBar();
            var p = self.pointToFrame(e.clientX, e.clientY);
            if (p && self.shown && self.shown.buttons.length) {
                self.send({ action: 'pointer', x: p.x, y: p.y, activate: true });
            }
        });
        root.addEventListener('mousemove', function () { self.showBar(); });

        video.addEventListener('loadedmetadata', this._onResize);
        video.addEventListener('resize', this._onResize);
        window.addEventListener('resize', this._onResize);
        window.addEventListener('keydown', this._onKey, true);

        document.body.appendChild(root);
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
        fetch(this.url(this.session.statePath) + '?since=' + since + '&waitMs=20000')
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
        clearTimeout(this.applyTimer);

        if (state.error) {
            this.message(state.error);
        } else if (state.ended) {
            this.message('The disc stopped.');
            this.showBar(true);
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
        var reached = force || (this.hls ? this.playingCc >= state.cc : false) ||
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

        var inTitle = state.domain === 'title' && state.position !== null && state.position !== undefined;
        this.seekable = inTitle;
        if (inTitle && document.activeElement !== this.range) {
            this.range.value = Math.round(state.position * 1000);
        }
        this.pauseButton.textContent = state.paused ? '▶' : '⏸';

        // Subtitle button: only where the disc has tracks (titles), labelled with what is on.
        var tracks = state.subtitles || [];
        var current = tracks.filter(function (t) { return t.id === state.subtitle; })[0];
        this.subtitleButton.style.display = tracks.length ? '' : 'none';
        this.subtitleButton.textContent = 'CC ' + (current ? (current.lang || ('#' + current.id)).toUpperCase() : 'off');
        this.layout();
    };

    /** Keeps the button layer exactly over the picture inside the letterboxed video element. */
    DvdMenuPlayer.prototype.layout = function () {
        var v = this.video;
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
        var x = (clientX - r.left) / r.width;
        var y = (clientY - r.top) / r.height;
        return (x < 0 || x > 1 || y < 0 || y > 1) ? null : { x: x, y: y };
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

    /** Steps through: off, then each subtitle track of the title, then off again. */
    DvdMenuPlayer.prototype.cycleSubtitle = function () {
        var state = this.shown || this.state;
        var tracks = (state && state.subtitles) || [];
        if (!tracks.length) { return; }
        var ids = [0].concat(tracks.map(function (t) { return t.id; }));
        var next = ids[(ids.indexOf(state.subtitle) + 1) % ids.length];
        this.send({ action: 'subtitle', stream: next });
    };

    DvdMenuPlayer.prototype.togglePause = function () {
        var paused = this.state && this.state.paused;
        if (paused) {
            this.send({ action: 'play' });
            this.video.play().catch(function () {});
        } else {
            this.send({ action: 'pause' });
            this.video.pause();
        }
    };

    DvdMenuPlayer.prototype.onKey = function (e) {
        var map = {
            ArrowUp: { action: 'up' },
            ArrowDown: { action: 'down' },
            ArrowLeft: { action: 'left' },
            ArrowRight: { action: 'right' },
            Enter: { action: 'ok' },
            PageDown: { action: 'next' },
            PageUp: { action: 'prev' },
            MediaTrackNext: { action: 'next' },
            MediaTrackPrevious: { action: 'prev' },
            m: { action: 'menu', menu: 'root' },
            M: { action: 'menu', menu: 'root' },
            t: { action: 'menu', menu: 'title' },
            T: { action: 'menu', menu: 'title' }
        };

        if (e.key === 's' || e.key === 'S' || e.key === 'Subtitle') {
            this.cycleSubtitle();
            e.preventDefault();
            e.stopImmediatePropagation();
            return;
        }

        var handled = true;
        var inMenu = this.shown && this.shown.buttons.length > 0;
        if (e.key === 'Escape' || e.key === 'BrowserBack' || e.key === 'GoBack') {
            this.close();
        } else if (e.key === 'Backspace') {
            this.send({ action: 'back' });
        } else if (e.key === ' ' || e.key === 'MediaPlayPause') {
            if (inMenu) { this.send({ action: 'ok' }); } else { this.togglePause(); }
        } else if (map[e.key]) {
            // Outside menus the arrow keys have nothing to select; keep them for the seek bar.
            if (!inMenu && e.key.indexOf('Arrow') === 0 && document.activeElement === this.range) {
                handled = false;
            } else {
                this.send(map[e.key]);
            }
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
        this.seek.classList.toggle('dvdm-hidden', !this.seekable);
        clearTimeout(this.hideTimer);
        if (!sticky) {
            this.hideTimer = setTimeout(function () {
                self.bar.classList.add('dvdm-hidden');
                self.seek.classList.add('dvdm-hidden');
            }, 3500);
        }
    };

    DvdMenuPlayer.prototype.message = function (text) {
        if (this.msg) { this.msg.textContent = text || ''; }
    };

    DvdMenuPlayer.prototype.close = function () {
        if (this.closed) { return; }
        this.closed = true;
        clearTimeout(this.hideTimer);
        clearTimeout(this.applyTimer);
        window.removeEventListener('keydown', this._onKey, true);
        window.removeEventListener('resize', this._onResize);
        if (this.hls) { this.hls.destroy(); }
        if (this.video) {
            this.video.pause();
            this.video.removeAttribute('src');
            this.video.load();
        }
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

    function isPlayable(itemId) {
        if (!support[itemId]) {
            support[itemId] = fetch(baseUrl() + '/Items/' + itemId, { headers: authHeaders() })
                .then(function (res) { return res.ok ? res.json() : { playable: false }; })
                .then(function (info) { return !!info.playable; })
                .catch(function () { delete support[itemId]; return false; });
        }
        return support[itemId];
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
            if (existing && existing.getAttribute('data-item') === itemId) { return; }
            if (existing) { existing.remove(); }

            // Placeholder first, so repeated mutations do not start repeated lookups.
            var button = el('button', 'button-flat detailButton ' + BUTTON_CLASS + ' hide');
            button.type = 'button';
            button.setAttribute('is', 'emby-button');
            button.setAttribute('data-item', itemId);
            button.title = 'Play with DVD menus';
            var content = el('div', 'detailButton-content');
            content.appendChild(el('span', 'material-icons detailButton-icon album'));
            button.appendChild(content);
            button.addEventListener('click', function () { play(itemId); });

            var playButton = container.querySelector('.btnPlay');
            if (playButton && playButton.nextSibling) {
                container.insertBefore(button, playButton.nextSibling);
            } else {
                container.appendChild(button);
            }

            isPlayable(itemId).then(function (ok) {
                // When it is not a DVD the hidden placeholder stays, so this page is not asked again.
                if (ok) { button.classList.remove('hide'); }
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
