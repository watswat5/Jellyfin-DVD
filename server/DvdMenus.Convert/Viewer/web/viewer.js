/*
 * The converter's test viewer (dvdmenus-convert view). Plays a converted folder with its menus
 * through the web client's DvdMenuPlayer, which switches to the compressed files for titles
 * (state.media). Around it: a debug panel (toggle with `), a side by side comparison with the
 * original disc, and a jump list of the titles in index.json.
 *
 * window.viewer holds the players and the last debug reading, for tools/viewer-test.js.
 */
(function () {
    'use strict';

    var base = window.location.origin + window.location.pathname.replace(/\/web\/[^/]*$/, '');
    var started = Date.now();
    var viewer = window.viewer = {
        left: null,
        right: null,
        index: null,
        debug: null,      // last Debug/{id} of the left session
        events: [],       // this page's own events (player switches, syncs)
        maxDriftMs: 0,    // largest |VM - reported position| while in step, this title
        maxLagMs: 0       // largest |VM - player| while in step, this title
    };

    function $(id) { return document.getElementById(id); }

    function el(tag, className, text) {
        var node = document.createElement(tag);
        if (className) { node.className = className; }
        if (text !== undefined) { node.textContent = text; }
        return node;
    }

    function time(ms) {
        if (ms === null || ms === undefined) { return '–'; }
        var total = Math.max(0, Math.floor(ms / 1000));
        var m = Math.floor(total / 60);
        var s = total % 60;
        var tenths = Math.floor(Math.max(0, ms) % 1000 / 100);
        return m + ':' + (s < 10 ? '0' : '') + s + '.' + tenths;
    }

    /** How far a file time is outside the VM's VOBU [vmFileMs, vmFileEndMs): 0 inside. */
    function outside(d, ms) {
        if (ms === null || d.vmFileMs === null || d.vmFileEndMs === null) { return null; }
        return ms < d.vmFileMs ? Math.round(ms - d.vmFileMs) : ms >= d.vmFileEndMs ? Math.round(ms - d.vmFileEndMs) : 0;
    }

    function note(text) {
        var line = ((Date.now() - started) / 1000).toFixed(3).padStart(9) + '  [page] ' + text;
        viewer.events.push(line);
        if (viewer.events.length > 400) { viewer.events.shift(); }
    }

    // ------------------------------------------------------------- players

    function openLeft() {
        viewer.left = new DvdMenus.DvdMenuPlayer({
            baseUrl: base,
            container: $('left'),
            onEvent: function (text) {
                note('left: ' + text);
                if (text.indexOf('media on') === 0 || text.indexOf('media restart') === 0) { viewer.maxDriftMs = 0; viewer.maxLagMs = 0; }
            },
            onClose: function () { note('left player closed'); viewer.left = null; }
        });
        viewer.left.open({ source: false });
    }

    function toggleCompare() {
        var pane = $('right');
        if (viewer.right) {
            viewer.right.close();
            viewer.right = null;
            pane.classList.add('hidden');
            $('compare').setAttribute('aria-pressed', 'false');
            $('sync').disabled = true;
            return;
        }

        pane.classList.remove('hidden');
        $('compare').setAttribute('aria-pressed', 'true');
        $('sync').disabled = false;
        viewer.right = new DvdMenus.DvdMenuPlayer({
            baseUrl: base,
            container: pane,
            keys: false,
            onClose: function () { viewer.right = null; pane.classList.add('hidden'); $('compare').setAttribute('aria-pressed', 'false'); }
        });
        viewer.right.open({ source: true });
        window.dispatchEvent(new Event('resize'));
    }

    /** Moves the source player to the left player's title and time (title time = file time for whole-chain files). */
    function syncToLeft() {
        var left = viewer.left;
        var right = viewer.right;
        if (!left || !right || !left.state || left.state.domain !== 'title') {
            note('sync: the left player is not in a title');
            return;
        }

        var title = left.state.title;
        var at = left.currentTimeMs() || 0;
        note('sync: source to title ' + title + ' at ' + time(at));
        right.send({ action: 'title', number: title });
        var tries = 0;
        var wait = setInterval(function () {
            tries++;
            var s = right.state;
            if ((s && s.domain === 'title' && s.title === title) || tries > 20) {
                clearInterval(wait);
                right.seekTo(at + tries * 250);
            }
        }, 250);
    }

    // ----------------------------------------------------------- jump list

    function showTitles(index) {
        viewer.index = index;
        $('name').textContent = (index.volumeId || 'Converted disc') + ' — ' + index.folder;
        $('compare').disabled = !index.hasSource;
        var list = $('titles');
        index.titles.forEach(function (t) {
            var b = el('button', 'title');
            b.type = 'button';
            b.setAttribute('data-vts', t.vts);
            b.setAttribute('data-pgc', t.pgc);
            b.appendChild(el('div', 'name', (t.number ? 'Title ' + t.number : 'No title') + ' · VTS ' + t.vts + ' PGC ' + t.pgc));
            b.appendChild(el('div', 'meta', (t.file || 'original MPEG-2') + ' · ' + time(t.durationMs).replace(/\.\d$/, '') +
                ' · ' + t.chapters.length + ' ch · ' + t.cells + ' cells'));
            b.disabled = !t.number;
            b.addEventListener('click', function () {
                if (viewer.left) {
                    note('jump: title ' + t.number);
                    viewer.left.send({ action: 'title', number: t.number });
                    viewer.left.root.focus();
                }
            });
            list.appendChild(b);
        });
    }

    // --------------------------------------------------------------- debug

    function row(table, name, value, cls) {
        var tr = el('tr');
        tr.appendChild(el('td', null, name));
        var td = el('td', cls || null, value === undefined || value === null ? '–' : String(value));
        tr.appendChild(td);
        table.appendChild(tr);
    }

    function allEvents() {
        var server = (viewer.debug && viewer.debug.events) || [];
        return server.map(function (l) { return l + ''; }).concat(viewer.events.map(function (l) { return l; }))
            .sort(function (a, b) { return parseFloat(a) - parseFloat(b); });
    }

    function renderDebug() {
        var panel = $('debug');
        var d = viewer.debug;
        var left = viewer.left;
        var state = left && left.state;
        if (panel.classList.contains('hidden')) { return; }
        while (panel.firstChild) { panel.removeChild(panel.firstChild); }

        panel.appendChild(el('h3', null, 'VM'));
        var vm = el('table');
        if (d) {
            row(vm, 'domain', d.domain);
            row(vm, 'title / chapter', d.title + ' / ' + d.chapter);
            row(vm, 'VTS / PGC / cell', d.vts + ' / ' + d.pgc + ' / ' + d.cell);
            row(vm, 'sector', d.sector);
            row(vm, 'VOBU PTM', d.ptm + ' (' + time(d.ptm / 90) + ')');
            row(vm, 'VM time', time(d.vmTimeMs));
        }
        panel.appendChild(vm);

        panel.appendChild(el('h3', null, 'Playing'));
        var play = el('table');
        if (d) {
            row(play, 'source', d.source === 'file' ? 'compressed file' : 'live menu stream (cc ' + d.cc + (d.run ? ', ' + d.run : '') + ')');
            if (d.source === 'file') {
                var media = left && left.media;
                var playerMs = left ? left.mediaTimeMs() : null;
                row(play, 'file', d.file + ' (g' + d.generation + (media ? ', ' + media.codec : '') + ')');
                row(play, 'player time', time(playerMs));
                row(play, 'playlist starts at', time(d.offsetMs));
                row(play, 'VM VOBU (vobus)', time(d.vmFileMs) + ' – ' + time(d.vmFileEndMs));
                row(play, 'reported', time(d.positionMs) + ' (' + d.positionAgeMs + ' ms ago)');
                row(play, 'drift (reported)', d.driftMs === null ? '–' : d.driftMs + ' ms' + (d.catchingUp ? ' (catching up)' : ''), d.catchingUp || Math.abs(d.driftMs) < 500 ? 'good' : 'bad');
                var lag = outside(d, playerMs);
                row(play, 'lag (player now)', lag === null ? '–' : lag + ' ms');
                row(play, 'max drift / lag', viewer.maxDriftMs + ' / ' + viewer.maxLagMs + ' ms');
                row(play, 'seeks', d.seeks + (d.endRequested ? ', running out the chain' : ''));
            }
        }
        panel.appendChild(play);

        if (state && state.media) {
            panel.appendChild(el('h3', null, 'Tracks (index.json)'));
            var tracks = el('table');
            state.media.audio.forEach(function (t) {
                row(tracks, 'audio ' + t.id + (t.id === state.media.audioTrack ? ' ▶' : ''),
                    (t.title || '') + ' [' + (t.lang || 'und') + ']' + (t.default ? ' default' : ''));
            });
            state.media.subtitles.forEach(function (t) {
                row(tracks, 'subtitle ' + t.id + (t.id === state.media.subtitleTrack ? ' ▶' : ''),
                    (t.title || '') + ' [' + (t.lang || 'und') + ']' + (t.forced ? ' forced' : '') + (t.default ? ' default' : ''));
            });
            panel.appendChild(tracks);
        }

        var head = el('h3', null, 'Events ');
        var copy = el('button', null, 'copy');
        copy.type = 'button';
        copy.addEventListener('click', function () {
            var text = allEvents().join('\n');
            (navigator.clipboard ? navigator.clipboard.writeText(text) : Promise.reject()).catch(function () {
                window.prompt('Event log', text);
            });
        });
        head.appendChild(copy);
        panel.appendChild(head);
        var log = el('pre', null, allEvents().slice(-60).join('\n'));
        panel.appendChild(log);
        log.scrollTop = log.scrollHeight;
    }

    function pollDebug() {
        var left = viewer.left;
        if (!left || !left.session) { setTimeout(pollDebug, 500); return; }
        fetch(base + '/Debug/' + left.session.sessionId)
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (d) {
                viewer.debug = d;
                if (d && d.source === 'file' && d.driftMs !== null && !d.catchingUp && d.positionAgeMs < 1500) {
                    viewer.maxDriftMs = Math.max(viewer.maxDriftMs, Math.abs(d.driftMs));
                    var lag = outside(d, left.mediaTimeMs());
                    if (lag !== null && !left.mediaVideo.paused) {
                        viewer.maxLagMs = Math.max(viewer.maxLagMs, Math.abs(lag));
                    }
                }
                renderDebug();
            })
            .catch(function () {})
            .then(function () { setTimeout(pollDebug, 500); });
    }

    function toggle(id, button) {
        var hidden = $(id).classList.toggle('hidden');
        $(button).setAttribute('aria-pressed', hidden ? 'false' : 'true');
        window.dispatchEvent(new Event('resize'));
        renderDebug();
    }

    // ---------------------------------------------------------------- start

    document.addEventListener('keydown', function (e) {
        if (e.key === '`') {
            toggle('debug', 'toggleDebug');
            e.preventDefault();
        }
    });
    $('toggleDebug').addEventListener('click', function () { toggle('debug', 'toggleDebug'); });
    $('toggleJump').addEventListener('click', function () { toggle('jump', 'toggleJump'); });
    $('compare').addEventListener('click', toggleCompare);
    $('sync').addEventListener('click', syncToLeft);

    fetch(base + '/Index').then(function (r) { return r.json(); }).then(showTitles).catch(function (e) { note('index: ' + e.message); });
    openLeft();
    pollDebug();
})();
