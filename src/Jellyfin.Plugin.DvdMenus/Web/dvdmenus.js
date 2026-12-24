/* SPDX-License-Identifier: GPL-2.0-or-later
 * DVD Menus web player for jellyfin-web (browsers and the iOS/Android apps' webviews).
 * Shows the disc's own menu clip with its highlights; the disc logic runs on the server (libdvdnav).
 * When the disc starts a title, the server hands the movie to this client's normal Jellyfin player.
 * No external requests: everything comes from this Jellyfin server. */
(function () {
    'use strict';
    if (window.DvdMenus) return;

    var BTN_CLASS = 'dvdm-open';
    var itemCache = {};
    var player = null;

    function api() { return window.ApiClient; }
    function token() { var c = api(); return c && c.accessToken ? c.accessToken() : ''; }
    function url(path) { return api().getUrl(path); }
    function assetUrl(path) { return path ? url(path) + (path.indexOf('?') < 0 ? '?' : '&') + 'ApiKey=' + encodeURIComponent(token()) : null; }

    function call(method, path, body, signal, keepalive) {
        return fetch(url(path), {
            method: method,
            keepalive: !!keepalive, // a request that must still go out while the page closes
            headers: Object.assign({ Authorization: 'MediaBrowser Token="' + token() + '"' }, body ? { 'Content-Type': 'application/json' } : {}),
            body: body ? JSON.stringify(body) : undefined,
            signal: signal
        }).then(function (r) {
            if (r.status === 204) return null;
            if (!r.ok) { var e = new Error('HTTP ' + r.status); e.status = r.status; throw e; }
            return r.json();
        });
    }

    function lang(l) { return (l || '').slice(0, 2).toLowerCase() || undefined; }

    // ---------------------------------------------------------------- item page: button + "default to disc menu"

    function currentItemId() {
        var m = /[?&]id=([0-9a-f]{32}|[0-9a-f-]{36})/i.exec(location.hash || location.search || '');
        return m ? m[1].replace(/-/g, '').toLowerCase() : null;
    }

    function itemInfo(id) {
        if (!itemCache[id]) itemCache[id] = call('GET', 'DvdMenus/Items/' + id).catch(function () { delete itemCache[id]; return { HasMenu: false }; });
        return itemCache[id];
    }

    function visiblePage() { return document.querySelector('#itemDetailPage:not(.hide), .itemDetailPage:not(.hide)'); }

    function decorate() {
        var id = currentItemId();
        var page = visiblePage();
        if (!id || !page || !api()) return;
        var bar = page.querySelector('.mainDetailButtons');
        if (!bar || bar.querySelector('.' + BTN_CLASS + '[data-id="' + id + '"]')) return;
        itemInfo(id).then(function (info) {
            if (!info || !info.HasMenu || currentItemId() !== id || bar.querySelector('.' + BTN_CLASS + '[data-id="' + id + '"]')) return;
            bar.querySelectorAll('.' + BTN_CLASS).forEach(function (b) { b.remove(); });
            var b = document.createElement('button');
            b.type = 'button';
            b.className = 'button-flat detailButton emby-button ' + BTN_CLASS;
            b.dataset.id = id;
            b.title = 'Play with disc menu';
            b.innerHTML = '<div class="detailButton-content"><span class="material-icons detailButton-icon album" aria-hidden="true"></span>' +
                '<span class="dvdm-label">Disc menu</span></div>';
            b.addEventListener('click', function (e) { e.preventDefault(); e.stopPropagation(); open(id); });
            var play = bar.querySelector('.btnPlay');
            if (play && play.nextSibling) bar.insertBefore(b, play.nextSibling); else bar.appendChild(b);
        });
    }

    // Play on a disc item opens the disc menu when the user chose that as their default.
    var settled = {};
    document.addEventListener('click', function (e) {
        var btn = e.target.closest && e.target.closest('.btnPlay');
        var page = visiblePage();
        if (!btn || !page || !page.contains(btn)) return;
        var info = settled[currentItemId()];
        if (info && info.HasMenu && info.DefaultToMenu) {
            e.preventDefault();
            e.stopImmediatePropagation();
            open(currentItemId());
        }
    }, true);

    new MutationObserver(function () {
        decorate();
        var id = currentItemId();
        if (id && visiblePage() && !(id in settled)) { settled[id] = null; itemInfo(id).then(function (i) { settled[id] = i; }); }
    }).observe(document.documentElement, { childList: true, subtree: true });
    window.addEventListener('hashchange', decorate);

    // ---------------------------------------------------------------- the player overlay

    function el(tag, cls, parent) {
        var e = document.createElement(tag);
        if (cls) e.className = cls;
        if (parent) parent.appendChild(e);
        return e;
    }

    function Player(itemId) {
        this.itemId = itemId;
        this.state = null;
        this.version = -1;
        this.closed = false;
        this.queue = Promise.resolve();
        this.tickSent = -1;
        this.stillTimer = null;
        this.lastSync = -1;
        this.build();
    }

    Player.prototype.build = function () {
        var root = this.root = el('div', 'dvdm-root');
        root.tabIndex = -1;
        root.setAttribute('role', 'dialog');
        root.setAttribute('aria-label', 'Disc menu');
        var stage = this.stage = el('div', 'dvdm-stage', root);
        var v = this.video = el('video', 'dvdm-video', stage);
        v.playsInline = true;
        v.setAttribute('playsinline', '');
        v.preload = 'auto';
        this.baseImg = el('img', 'dvdm-layer', stage);
        this.btnLayer = el('div', 'dvdm-buttons', stage);
        this.msg = el('div', 'dvdm-msg', root);
        var bar = this.bar = el('div', 'dvdm-bar', root);
        var self = this;
        var buttons = [['Menu', function () { self.menu('root'); }], ['Resume', function () { self.menu('resume'); }], ['Title', function () { self.menu('title'); }], ['Audio', function () { self.menu('audio'); }],
            ['Subtitles', function () { self.menu('sub'); }], ['Options', function () { self.toggleOptions(); }]];
        if (document.fullscreenEnabled) buttons.push(['Full screen', function () { self.fullscreen(); }]);
        buttons.push(['Exit', function () { self.close(); }]);
        buttons.forEach(function (b) {
            var x = el('button', 'dvdm-barbtn', bar);
            x.type = 'button';
            x.textContent = b[0];
            x.addEventListener('click', function (e) { e.stopPropagation(); self.userGesture(); b[1](); });
            if (b[0] === 'Options') self.optionsBtn = x;
        });
        // the server keeps a helper process per open menu: free it when the tab is closed or reloaded. jellyfin-web sends
        // an event of its own with the same name each time it changes views (also when the movie starts): not that one
        window.addEventListener('pagehide', this.onLeave = function (e) { if (e.isTrusted) self.endSession(true); });
        v.addEventListener('timeupdate', function () { self.onTime(); });
        v.addEventListener('ended', function () { self.onClipEnd(); });
        this.onKey = function (e) { self.key(e); };
        this.btnLayer.addEventListener('mousemove', function (e) { self.hover(e); });
        this.btnLayer.addEventListener('click', function (e) { self.tap(e); });
        window.addEventListener('resize', this.onResize = function () { self.layout(); });
    };

    Player.prototype.show = function (on) {
        if (on && !this.root.parentNode) document.body.appendChild(this.root);
        this.root.classList.toggle('dvdm-hidden', !on);
        if (on) {
            document.addEventListener('keydown', this.onKey, true);
            this.root.focus({ preventScroll: true });
            this.layout();
        } else {
            document.removeEventListener('keydown', this.onKey, true);
            try { this.video.pause(); } catch (e) { /* ignore */ }
        }
    };

    Player.prototype.start = function () {
        var self = this;
        this.show(true);
        this.message('Loading the disc menu…');
        var nav = navigator.language;
        return call('POST', 'DvdMenus/Sessions', { ItemId: this.itemId, Client: 'web', MenuLang: lang(nav), AudioLang: lang(nav), SubLang: lang(nav) })
            .then(function (s) {
                self.id = s.SessionId;
                if (self.closed) { self.endSession(); return; } // left while it was still loading
                self.apply(s);
                self.poll();
                self.watchPlayback();
            })
            .catch(function (e) {
                if (self.closed) return;
                self.message(e.status === 503 ? 'Too many disc menus are open on this server. Try again in a moment.' : 'The disc menu could not be opened.');
                setTimeout(function () { self.close(); }, 3000);
            });
    };

    // Browsers only autoplay with sound after a user gesture (Safari/iOS strictly), e.g. not when a movie ended by
    // itself. Then the menu plays muted, like a muted TV, and the next key or tap turns the sound on.
    Player.prototype.autoplayBlocked = function () {
        var self = this, v = this.video;
        if (v.muted) { this.message('Press OK or click to start the menu'); return; }
        v.muted = true;
        this.autoMuted = true;
        var p = v.play();
        var ok = function () { self.message('Sound is off: press any key or tap to hear the menu'); };
        var fail = function () { self.message('Press OK or click to start the menu'); };
        if (p && p.then) p.then(ok, fail); else ok();
    };

    Player.prototype.userGesture = function () {
        if (!this.autoMuted) return;
        this.autoMuted = false;
        this.video.muted = false;
        this.message('');
        if (this.video.paused && !(this.state && this.state.Menu && this.state.Menu.Still >= 0)) this.video.play();
    };

    Player.prototype.message = function (t) {
        this.msg.textContent = t || '';
        this.msg.classList.toggle('dvdm-show', !!t);
    };

    // long-poll: the server answers when the state changes (also while the movie plays)
    Player.prototype.poll = function () {
        var self = this;
        if (this.closed) return;
        this.pollAbort = new AbortController();
        call('GET', 'DvdMenus/Sessions/' + this.id + '?since=' + this.version + '&wait=25', null, this.pollAbort.signal)
            .then(function (s) { self.apply(s); self.poll(); })
            .catch(function (e) {
                if (self.closed) return;
                if (e.status === 404) { self.close(); return; }
                setTimeout(function () { self.poll(); }, 2000);
            });
    };

    Player.prototype.send = function (body, path) {
        var self = this;
        this.queue = this.queue.then(function () {
            if (self.closed) return null;
            return call('POST', 'DvdMenus/Sessions/' + self.id + '/' + (path || 'Input'), body).then(function (s) { self.apply(s); })
                .catch(function (e) {
                    if (e.status === 404) { self.close(); return; }
                    // a lost "clip reached its end" would leave the menu standing there: let it be sent again
                    self.tickSent = -1;
                    if (self.video.ended) setTimeout(function () { if (!self.closed) self.onClipEnd(); }, 1500);
                });
        });
        return this.queue;
    };

    Player.prototype.clipTime = function () { return Math.round(this.video.currentTime * 90000); };

    Player.prototype.apply = function (s) {
        if (!s || this.closed || s.Version <= this.version) return;
        var prev = this.state;
        this.state = s;
        this.version = s.Version;
        window.DvdMenus.lastState = s;
        clearTimeout(this.stillTimer);
        if (s.Mode === 'menu' && s.Menu) {
            this.show(true);
            this.message('');
            this.renderMenu(s.Menu, prev && prev.Menu);
        } else if (s.Mode === 'play') {
            this.message('');
            this.show(false); // the server has told this client's Jellyfin player to start the title
            this.lastSync = -1;
        } else if (s.Mode === 'menu-pending') {
            this.show(true);
            this.message('');
        } else if (s.Mode === 'ended') {
            this.close();
        } else if (s.Mode === 'error') {
            this.show(true);
            this.message('The disc menu stopped (' + (s.Error || 'error') + '). Normal Play still works.');
            var self = this;
            setTimeout(function () { self.close(); }, 4000);
        }
    };

    Player.prototype.renderMenu = function (m, old) {
        var v = this.video;
        var src = assetUrl(m.H264);
        var t = m.Time / 90000;
        this.stage.dataset.aspect = m.Aspect;
        this.layout();
        if (src && v.dataset.src !== m.H264) {
            v.dataset.src = m.H264;
            v.src = src;
            v.currentTime = t;
        } else if (m.Restart || !old || old.ClipId !== m.ClipId || Math.abs(v.currentTime - t) > 0.5 || m.Still >= 0) {
            if (Math.abs(v.currentTime - t) > 0.04) v.currentTime = t;
        }
        this.tickSent = -1;
        var self = this;
        if (m.Still >= 0) {
            v.pause();
            if (m.Still < 255) this.stillTimer = setTimeout(function () { self.send({ StillDone: true }); }, m.Still * 1000);
        } else {
            var p = v.play();
            if (p && p.catch) p.catch(function () { self.autoplayBlocked(); });
        }
        // highlights
        this.baseImg.src = m.Base ? assetUrl(m.Base) : '';
        this.baseImg.style.display = m.Base ? '' : 'none';
        this.btnLayer.innerHTML = '';
        this.btns = {};
        var w = m.FrameWidth, h = m.FrameHeight;
        (m.Buttons || []).forEach(function (b) {
            var d = el('div', 'dvdm-btn', self.btnLayer);
            d.style.left = (b.X0 / w * 100) + '%';
            d.style.top = (b.Y0 / h * 100) + '%';
            d.style.width = ((b.X1 - b.X0 + 1) / w * 100) + '%';
            d.style.height = ((b.Y1 - b.Y0 + 1) / h * 100) + '%';
            d.dataset.n = b.N;
            if (b.Select) { var i = el('img', 'dvdm-sel', d); i.src = assetUrl(b.Select); i.alt = ''; }
            if (b.Action) { var a = el('img', 'dvdm-act', d); a.src = assetUrl(b.Action); a.alt = ''; }
            self.btns[b.N] = { dto: b, el: d };
        });
        this.highlight(m.Highlighted);
    };

    Player.prototype.highlight = function (n) {
        this.current = n;
        for (var k in this.btns) this.btns[k].el.classList.toggle('dvdm-on', +k === n);
    };

    Player.prototype.flashAction = function (n) {
        var b = this.btns && this.btns[n];
        if (!b) return;
        b.el.classList.add('dvdm-active');
        setTimeout(function () { b.el.classList.remove('dvdm-active'); }, 250);
    };

    Player.prototype.layout = function () {
        var wide = this.stage.dataset.aspect === '16:9';
        var ar = wide ? 16 / 9 : 4 / 3;
        var W = window.innerWidth, H = window.innerHeight;
        var w = Math.min(W, H * ar), h = w / ar;
        this.stage.style.width = w + 'px';
        this.stage.style.height = h + 'px';
    };

    Player.prototype.onTime = function () {
        var m = this.state && this.state.Mode === 'menu' && this.state.Menu;
        if (!m || m.Still >= 0 || m.NextSync == null) return;
        var ct = this.clipTime();
        if (ct + 1500 >= m.NextSync && this.tickSent !== this.version) {
            this.tickSent = this.version;
            this.send({ Event: 'tick', ClipTime: Math.max(ct, m.NextSync) }, 'Sync');
        }
    };

    Player.prototype.onClipEnd = function () {
        var m = this.state && this.state.Mode === 'menu' && this.state.Menu;
        if (!m || m.Still >= 0 || this.tickSent === this.version) return;
        this.tickSent = this.version;
        this.send({ Event: 'tick', ClipTime: m.ClipDuration }, 'Sync');
    };

    var DIRS = { ArrowUp: 'up', ArrowDown: 'down', ArrowLeft: 'left', ArrowRight: 'right' };

    Player.prototype.key = function (e) {
        var k = e.key;
        if (e.ctrlKey || e.altKey || e.metaKey) return;
        if (k === 'Escape' || k === 'Backspace' || k === 'BrowserBack' || k === 'GoBack') {
            // also while the menu is loading or shows an error
            if (this.options) this.toggleOptions(); else this.close();
            e.preventDefault();
            e.stopPropagation();
            return;
        }
        if (k === 'Tab') { this.bar.classList.add('dvdm-keys'); return; }
        // the bar and the options work with Tab, Enter and Space like any other page
        if (e.target && (this.bar.contains(e.target) || (this.options && this.options.contains(e.target)))) { e.stopPropagation(); return; }
        if (!this.state || this.state.Mode !== 'menu') return;
        this.userGesture();
        var handled = true;
        if (DIRS[k]) {
            var b = this.btns && this.btns[this.current];
            if (b) {
                var next = b.dto[k.slice(5)];
                if (next && this.btns[next]) this.highlight(next); // optimistic; the server's answer wins
            }
            this.send({ Key: DIRS[k], ClipTime: this.clipTime() });
        } else if (k === 'Enter' || k === ' ') {
            if (!e.repeat) { // a held key must not press the buttons of the next menu too
                this.flashAction(this.current);
                this.send({ Key: 'enter', ClipTime: this.clipTime() });
            }
        } else if (/^[1-9]$/.test(k)) {
            // number keys pick a button, as on a remote; Enter presses it
            if (this.btns && this.btns[k]) {
                this.highlight(+k);
                this.send({ Button: +k, Activate: false, ClipTime: this.clipTime() });
            }
        } else if (k === 'f' || k === 'F') {
            this.fullscreen();
        } else if (k === 'm' || k === 'M' || k === 'ContextMenu') {
            this.menu('root');
        } else if (k === 't' || k === 'T') {
            this.menu('title');
        } else handled = false;
        if (handled) { e.preventDefault(); e.stopPropagation(); }
    };

    Player.prototype.buttonAt = function (e) {
        var d = e.target.closest && e.target.closest('.dvdm-btn');
        return d ? +d.dataset.n : 0;
    };

    Player.prototype.hover = function (e) {
        var n = this.buttonAt(e);
        if (!n || n === this.current) return;
        this.highlight(n);
        this.send({ Button: n, Activate: false, ClipTime: this.clipTime() });
    };

    Player.prototype.tap = function (e) {
        this.userGesture();
        var n = this.buttonAt(e);
        if (this.video.paused && !(this.state && this.state.Menu && this.state.Menu.Still >= 0)) this.video.play();
        if (!n) return;
        this.highlight(n);
        this.flashAction(n);
        this.send({ Button: n, Activate: true, ClipTime: this.clipTime() });
    };

    Player.prototype.menu = function (which) { this.send({ Menu: which }); };

    Player.prototype.fullscreen = function () {
        if (!document.fullscreenEnabled) return;
        var p = document.fullscreenElement ? document.exitFullscreen() : document.documentElement.requestFullscreen();
        if (p && p.catch) p.catch(function () { /* not allowed here */ });
    };

    // ---- the user's own settings, kept on the server for all their devices
    Player.prototype.toggleOptions = function () {
        var self = this;
        if (this.options) {
            this.options.remove();
            this.options = null;
            this.optionsBtn.setAttribute('aria-expanded', 'false');
            this.root.focus({ preventScroll: true });
            return;
        }
        var box = this.options = el('div', 'dvdm-options', this.root);
        box.setAttribute('role', 'group');
        box.setAttribute('aria-label', 'Disc menu options');
        this.optionsBtn.setAttribute('aria-expanded', 'true');
        var note = el('p', 'dvdm-optnote', box);
        note.setAttribute('role', 'status');
        note.textContent = 'Loading…';
        call('GET', 'DvdMenus/UserSettings').then(function (s) {
            if (self.options !== box) return;
            note.textContent = 'Saved for you on every device. Applies from the next time you open a disc.';
            var first = null;
            [['DefaultToMenu', 'Play opens the disc menu'], ['SkipWarnings', 'Skip warnings and trailers before the menu']].forEach(function (o) {
                var l = document.createElement('label');
                var c = el('input', '', l);
                c.type = 'checkbox';
                c.checked = !!s[o[0]];
                l.appendChild(document.createTextNode(o[1]));
                box.insertBefore(l, note);
                first = first || c;
                c.addEventListener('change', function () {
                    var old = s[o[0]];
                    s[o[0]] = c.checked;
                    call('POST', 'DvdMenus/UserSettings', s).then(function () {
                        note.textContent = 'Saved.';
                        itemCache = {};
                        settled = {};
                    }, function () {
                        s[o[0]] = c.checked = old;
                        note.textContent = 'Could not save. Check the connection and try again.';
                    });
                });
            });
            first.focus();
        }, function () { note.textContent = 'Could not load your options.'; });
    };

    // While a title plays in jellyfin-web's own player: report the exact position at the disc's sync points and on seeks,
    // and let M / the Disc menu button go back to the disc menu with a resume point.
    Player.prototype.watchPlayback = function () {
        var self = this;
        this.watchTimer = setInterval(function () {
            var s = self.state;
            if (!s || s.Mode !== 'play' || !s.Play) return;
            var v = document.querySelector('video.htmlvideoplayer');
            if (!v || v === self.hooked) { if (v) self.ensureOsdButton(); return; }
            self.hooked = v;
            var report = function (event) {
                var st = self.state;
                if (!st || st.Mode !== 'play' || !st.Play) return;
                var ticks = Math.round(v.currentTime * 1e7) + (self.offsetTicks(v) || 0);
                self.send({ Event: event, ItemId: st.Play.ItemId, PositionTicks: ticks, Paused: v.paused }, 'Sync');
            };
            v.addEventListener('timeupdate', function () {
                var st = self.state;
                if (!st || st.Mode !== 'play' || !st.Play) return;
                var ticks = Math.round(v.currentTime * 1e7) + (self.offsetTicks(v) || 0);
                var due = (st.Play.SyncTicks || []).filter(function (x) { return x <= ticks && x > self.lastSync; });
                if (due.length) { self.lastSync = due[due.length - 1]; report('progress'); }
            });
            v.addEventListener('seeked', function () { self.lastSync = -1; report('seek'); });
            v.addEventListener('pause', function () { report('progress'); });
            self.ensureOsdButton();
        }, 500);
        document.addEventListener('keydown', this.onPlayKey = function (e) {
            if (!self.state || self.state.Mode !== 'play' || !(e.key === 'm' || e.key === 'M' || e.key === 'ContextMenu')) return;
            e.preventDefault();
            e.stopPropagation();
            self.toDiscMenu();
        }, true);
    };

    /** Transcoded streams start at the requested position: the player's time is then relative to it. */
    Player.prototype.offsetTicks = function (v) {
        var src = v.currentSrc || '';
        var m = /[?&]StartTimeTicks=(\d+)/i.exec(src);
        return m && !/\.mkv|static=true/i.test(src) ? +m[1] : 0;
    };

    Player.prototype.toDiscMenu = function () {
        var st = this.state;
        var v = document.querySelector('video.htmlvideoplayer');
        if (!st || !st.Play || !v) return;
        var ticks = Math.round(v.currentTime * 1e7) + (this.offsetTicks(v) || 0);
        this.send({ Event: 'menu', ItemId: st.Play.ItemId, PositionTicks: ticks }, 'Sync');
    };

    Player.prototype.ensureOsdButton = function () {
        var osd = document.querySelector('.videoOsdBottom .buttons, .videoOsdBottom .osdControls .buttons');
        if (!osd || osd.querySelector('.dvdm-osd')) return;
        var self = this;
        var b = document.createElement('button');
        b.type = 'button';
        b.className = 'autoSize paper-icon-button-light dvdm-osd';
        b.title = 'Disc menu (M)';
        b.innerHTML = '<span class="largePaperIconButton material-icons album" aria-hidden="true"></span>';
        b.addEventListener('click', function (e) { e.stopPropagation(); self.toDiscMenu(); });
        osd.insertBefore(b, osd.firstChild);
    };

    Player.prototype.endSession = function (leaving) {
        if (!this.id || this.ended) return;
        this.ended = true;
        call('DELETE', 'DvdMenus/Sessions/' + this.id, null, null, leaving).catch(function () { /* expired anyway */ });
    };

    Player.prototype.close = function () {
        if (this.closed) return;
        this.closed = true;
        window.removeEventListener('pagehide', this.onLeave);
        clearTimeout(this.stillTimer);
        clearInterval(this.watchTimer);
        if (this.pollAbort) this.pollAbort.abort();
        document.removeEventListener('keydown', this.onKey, true);
        if (this.onPlayKey) document.removeEventListener('keydown', this.onPlayKey, true);
        window.removeEventListener('resize', this.onResize);
        try { this.video.pause(); this.video.removeAttribute('src'); this.video.load(); } catch (e) { /* ignore */ }
        if (this.root.parentNode) this.root.parentNode.removeChild(this.root);
        this.endSession();
        if (player === this) player = null;
    };

    function open(itemId) {
        if (player) player.close();
        player = new Player(itemId);
        return player.start();
    }

    window.DvdMenus = {
        open: open,
        close: function () { if (player) player.close(); },
        get player() { return player; },
        lastState: null
    };
})();
