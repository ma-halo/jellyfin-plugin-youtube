// "YouTube" in a user's settings: search YouTube, follow creators by their address, or sign in to Google and choose
// from your subscriptions. In the player: a progress bar while a video is downloaded before it plays. On the pages: the
// day a video came out, its Media Info collected when asked for, and an administrator's button that downloads it.
// Everything goes through the plugin with the user's own Jellyfin login; text is only ever set as text.
(() => {
    'use strict';
    if (window.youTubePluginAccount) return;
    window.youTubePluginAccount = true;

    let overlay = null;
    let polling = null;

    const element = (tag, parent, text, style) => {
        const node = parent.appendChild(document.createElement(tag));
        if (text !== undefined && text !== null) node.textContent = text;
        if (style) node.style.cssText = style;
        return node;
    };

    const button = (parent, label, action, primary) => {
        const node = element('button', parent, label);
        node.type = 'button';
        node.className = `raised emby-button${primary ? ' button-submit' : ''}`;
        node.style.cssText = 'margin:.3em .6em .3em 0;padding:.7em 1.4em;';
        node.addEventListener('click', action);
        return node;
    };

    const picture = (parent, url) => {
        if (!/^https:\/\//.test(url || '')) return;
        const image = element('img', parent, null, 'width:2em;height:2em;border-radius:50%;');
        image.src = url;
        image.alt = '';
        image.referrerPolicy = 'no-referrer';
    };

    async function call(method, path, body) {
        const options = { type: method, url: ApiClient.getUrl(path), dataType: 'json' };
        if (body !== undefined) Object.assign(options, { data: JSON.stringify(body), contentType: 'application/json' });
        try {
            return await ApiClient.ajax(options);
        } catch (response) {
            const answer = await response?.json?.().catch(() => null);
            throw new Error(answer?.detail || 'The request failed.');
        }
    }

    function stopPolling() {
        clearTimeout(polling?.timer);
        polling = null;
    }

    function close() {
        stopPolling();
        overlay?.remove();
        overlay = null;
    }

    function open() {
        close();
        overlay = element('div', document.body, null,
            'position:fixed;inset:0;z-index:10000;background:rgba(0,0,0,.75);display:flex;justify-content:center;align-items:flex-start;overflow:auto;padding:3vh 3vw;');
        overlay.className = 'ytAccount';
        const box = element('div', overlay, null,
            'background:#202020;color:#eee;border-radius:.5em;width:min(46em,100%);padding:1.4em;box-sizing:border-box;');
        box.setAttribute('role', 'dialog');
        const head = element('div', box, null, 'display:flex;justify-content:space-between;align-items:center;gap:1em;');
        element('h2', head, 'YouTube', 'margin:0;');
        button(head, 'Close', close).classList.add('ytClose');
        const note = element('p', box, '', 'min-height:1.4em;');
        note.className = 'ytNote';
        const body = element('div', box);
        body.className = 'ytBody';
        load(body, note);
    }

    async function load(body, note) {
        body.textContent = 'Loading…';
        try {
            show(body, note, await call('GET', 'YouTube/me'));
        } catch (error) {
            body.textContent = '';
            note.textContent = error.message;
        }
    }

    /** Runs a change, keeping the controls off meanwhile, and shows what comes back. */
    async function change(body, note, method, path, payload, done, working) {
        const controls = [...body.querySelectorAll('button,input')].filter(n => !n.disabled);
        controls.forEach(n => { n.disabled = true; });
        note.textContent = working || 'Working…';
        try {
            const answer = await call(method, path, payload);
            note.textContent = done;
            show(body, note, answer);
        } catch (error) {
            note.textContent = error.message;
            controls.forEach(n => { n.disabled = false; });
        }
    }

    function show(body, note, me) {
        body.textContent = '';
        searching(body, note, me.search);
        followed(body, note, me);
        google(body, note, me);
    }

    const length = seconds => {
        if (!(seconds > 0)) return '';
        const total = Math.round(seconds);
        const two = n => String(n).padStart(2, '0');
        const hours = Math.floor(total / 3600);
        const minutes = Math.floor(total / 60) % 60;
        return hours ? `${hours}:${two(minutes)}:${two(total % 60)}` : `${minutes}:${two(total % 60)}`;
    };

    function searching(body, note, search) {
        const saved = search.results.length > 0 || search.found > 0;
        if (!search.enabled && !saved) return;
        const section = element('div', body);
        section.className = 'ytSearch';
        element('h3', section, 'Search YouTube');
        if (search.enabled) {
            const form = element('form', section, null, 'display:flex;gap:.6em;align-items:center;flex-wrap:wrap;');
            const input = element('input', form, null, 'flex:1;min-width:14em;padding:.6em;box-sizing:border-box;');
            input.type = 'search';
            input.className = 'ytQuery';
            input.maxLength = 100;
            input.placeholder = 'Search all of YouTube';
            input.value = search.query || '';
            button(form, 'Search', () => form.requestSubmit(), true).classList.add('ytFind');
            form.addEventListener('submit', event => {
                event.preventDefault();
                if (input.value.trim()) {
                    change(body, note, 'POST', 'YouTube/me/search', { Query: input.value },
                        'Saved under Channels → YouTube → Search results.', 'Searching YouTube…');
                }
            });
            element('p', section, 'In Jellyfin’s own search, start with “yt” (like “yt cats”) to search YouTube from any app.',
                'font-size:.85em;opacity:.65;');
        }
        if (search.results.length) {
            const list = element('div', section, null, 'max-height:45vh;overflow:auto;border:1px solid #444;border-radius:.3em;');
            list.className = 'ytResults';
            for (const video of search.results) {
                const row = element(video.itemId ? 'a' : 'div', list, null,
                    'display:flex;align-items:center;gap:.7em;padding:.45em .7em;color:inherit;text-decoration:none;');
                if (video.itemId) {
                    row.href = `#/details?id=${encodeURIComponent(video.itemId)}&serverId=${encodeURIComponent(ApiClient.serverId())}`;
                    row.addEventListener('click', () => setTimeout(close));   // after the link has been followed
                }
                if (/^https:\/\//.test(video.thumbnail || '')) {
                    const image = element('img', row, null, 'width:6em;aspect-ratio:16/9;object-fit:cover;border-radius:.2em;flex:none;');
                    image.src = video.thumbnail;
                    image.alt = '';
                    image.loading = 'lazy';
                    image.referrerPolicy = 'no-referrer';
                }
                const text = element('div', row, null, 'min-width:0;');
                element('div', text, video.title);
                element('div', text, [video.channel, video.live ? 'Live' : length(video.duration)].filter(Boolean).join(' · '),
                    'font-size:.8em;opacity:.65;');
            }
        }
        if (saved) {
            button(section, 'Clear search results', () => change(body, note, 'DELETE', 'YouTube/me/search', undefined,
                'Search results cleared.')).classList.add('ytClear');
        }
    }

    function followed(body, note, me) {
        element('h3', body, `Creators you follow (${me.creators.length} of ${me.limit})`);
        const form = element('form', body, null, 'display:flex;gap:.6em;align-items:center;flex-wrap:wrap;');
        const input = element('input', form, null, 'flex:1;min-width:14em;padding:.6em;box-sizing:border-box;');
        input.type = 'text';
        input.className = 'ytAddress';
        input.placeholder = '@name or a YouTube channel address';
        button(form, 'Follow', () => form.requestSubmit(), true).classList.add('ytFollow');
        form.addEventListener('submit', event => {
            event.preventDefault();
            if (input.value.trim()) {
                change(body, note, 'POST', 'YouTube/me/creators', { Address: input.value },
                    'Added. Their videos appear under Channels → YouTube.', 'Asking YouTube…');
            }
        });
        const list = element('div', body, null, 'margin-top:.6em;');
        list.className = 'ytCreators';
        for (const creator of me.creators) {
            const row = element('div', list, null, 'display:flex;align-items:center;gap:.7em;padding:.3em 0;');
            picture(row, creator.thumbnail);
            const text = element('div', row, null, 'flex:1;');
            element('div', text, creator.title);
            element('div', text, creator.status + (creator.fromGoogle ? ' · from your subscriptions' : ''), 'font-size:.8em;opacity:.65;');
            button(row, 'Remove', () => change(body, note, 'DELETE', `YouTube/me/creators/${encodeURIComponent(creator.channelId)}`,
                undefined, `${creator.title} removed.`)).classList.add('ytRemove');
        }
    }

    function google(body, note, me) {
        const section = element('div', body);
        section.className = 'ytGoogle';
        element('h3', section, 'Your Google account');
        const state = me.google;
        if (!state.connected) {
            if (!state.available) {
                element('p', section, 'Google sign-in is not set up on this server. You can still follow creators by their address.');
                return;
            }
            element('p', section, 'Sign in to choose creators from your subscriptions. Only read access is asked for, '
                + 'and it is not used to play videos: members-only videos are not available.');
            button(section, 'Connect Google', () => signIn(section, body, note), true).classList.add('ytConnect');
            return;
        }
        element('p', section, state.accountName ? `Connected: ${state.accountName}` : 'Connected.').className = 'ytConnected';
        picker(section, body, note, me);
    }

    // Jellyfin's phone and desktop apps open an address in the device's own browser when asked this way (Google refuses
    // to sign anybody in inside an app's web view); a browser opens a new tab
    function openOutside(address) {
        if (window.NativeShell?.openUrl) window.NativeShell.openUrl(address, '_blank');
        else window.open(address, '_blank', 'noopener,noreferrer');
    }

    /** Puts text on the clipboard; false when the browser does not let it. */
    async function copy(text) {
        try {
            await navigator.clipboard.writeText(text);
            return true;
        } catch {
            // browsers offer that over HTTPS only, and not every app does: the older way works there
            const holder = element('textarea', document.body, text, 'position:fixed;top:0;left:0;opacity:0;');
            holder.readOnly = true;
            holder.select();
            holder.setSelectionRange(0, text.length);
            let copied = false;
            try {
                copied = document.execCommand('copy');
            } catch {
                // said below
            }
            holder.remove();
            return copied;
        }
    }

    // Google's sign-in for devices without a keyboard: type the code shown here at the address shown here
    async function signIn(section, body, note) {
        stopPolling();
        note.textContent = 'Asking Google for a code…';
        let start;
        try {
            start = await call('POST', 'YouTube/me/google/signin', {});
        } catch (error) {
            note.textContent = error.message;
            return;
        }
        note.textContent = '';
        section.textContent = '';
        element('h3', section, 'Your Google account');
        const line = element('p', section, 'Open ');
        const address = /^https:\/\//.test(start.verificationUrl) ? start.verificationUrl : null;
        if (address) {
            const link = element('a', line, address.replace(/^https:\/\/(www\.)?/, ''), 'color:#00a4dc;');
            link.href = address;
            link.target = '_blank';
            link.rel = 'noopener noreferrer';
            link.addEventListener('click', event => {
                event.preventDefault();
                openOutside(address);
            });
        } else {
            element('span', line, start.verificationUrl);
        }
        element('span', line, ', here or on any other device, and enter this code:');
        element('div', section, start.userCode, 'font-size:2em;letter-spacing:.15em;font-family:monospace;margin:.3em 0;user-select:all;').className = 'ytCode';
        // each button on a line of its own, the code's first; the answer is on the button, as the note at the top of the
        // page may be scrolled out of sight
        const label = 'Copy code to clipboard';
        let restore = null;
        const copying = button(element('div', section), label, async () => {
            const copied = await copy(start.userCode);
            copying.textContent = copied ? 'Code copied' : 'Could not copy: select the code above';
            clearTimeout(restore);
            restore = setTimeout(() => { copying.textContent = label; }, 3000);
        });
        copying.classList.add('ytCopy');
        if (address) {
            // only on a press: a browser blocks a tab that opens by itself
            button(element('div', section), window.NativeShell?.openUrl ? 'Open sign-in page in browser' : 'Open sign-in page in new tab',
                () => openOutside(address), true).classList.add('ytOpen');
        }
        element('p', section, 'Waiting for Google…', 'opacity:.7;');
        button(section, 'Cancel', () => { stopPolling(); load(body, note); });

        const mine = polling = { timer: null };
        const wait = Math.max(1, start.interval) * 1000;
        const ask = async () => {
            try {
                const answer = await call('POST', 'YouTube/me/google/poll', {});
                if (polling !== mine) return;
                if (answer.state === 'pending') {
                    mine.timer = setTimeout(ask, wait);
                    return;
                }
                stopPolling();
                if (answer.state === 'connected') {
                    note.textContent = 'Google is connected. Choose the creators to follow.';
                    show(body, note, answer.me);
                } else {
                    note.textContent = answer.state === 'denied' ? 'The sign-in was refused at Google.' : 'The code expired. Connect again.';
                    load(body, note);
                }
            } catch (error) {
                if (polling !== mine) return;
                stopPolling();
                note.textContent = error.message;
                load(body, note);
            }
        };
        mine.timer = setTimeout(ask, wait);
    }

    function picker(section, body, note, me) {
        const subscriptions = [...me.google.subscriptions].sort((a, b) => b.followed - a.followed);
        const byAddress = me.creators.filter(c => !c.fromGoogle);
        const room = Math.max(0, me.limit - byAddress.length);
        const count = element('p', section);
        const search = element('input', section, null, 'width:100%;padding:.6em;box-sizing:border-box;margin-bottom:.6em;');
        search.type = 'search';
        search.placeholder = 'Search your subscriptions';
        const list = element('div', section, null, 'max-height:40vh;overflow:auto;border:1px solid #444;border-radius:.3em;');
        const boxes = [];
        const recount = () => {
            const chosen = boxes.filter(b => b.checked && !b.dataset.manual).length;
            count.textContent = `${chosen} of ${room} chosen from your subscriptions`;
            for (const b of boxes) b.disabled = !!b.dataset.manual || (!b.checked && chosen >= room);
        };
        for (const channel of subscriptions) {
            const row = element('label', list, null, 'display:flex;align-items:center;gap:.7em;padding:.45em .7em;cursor:pointer;');
            row.dataset.title = channel.title.toLowerCase();
            const box = element('input', row);
            box.type = 'checkbox';
            box.checked = channel.followed;
            box.value = channel.channelId;
            if (byAddress.some(c => c.channelId === channel.channelId)) box.dataset.manual = '1';
            box.addEventListener('change', recount);
            boxes.push(box);
            picture(row, channel.thumbnail);
            element('div', row, channel.title + (box.dataset.manual ? ' (added by address)' : ''));
        }
        if (!subscriptions.length) element('p', list, 'No subscriptions listed. Press "Refresh subscriptions" to read them again.', 'padding:0 .7em;');
        search.addEventListener('input', () => {
            const wanted = search.value.trim().toLowerCase();
            for (const row of list.querySelectorAll('label')) row.style.display = row.dataset.title.includes(wanted) ? 'flex' : 'none';
        });
        recount();

        const actions = element('div', section, null, 'margin-top:.8em;');
        button(actions, 'Save', () => change(body, note, 'PUT', 'YouTube/me/google/follow',
            { ChannelIds: boxes.filter(b => b.checked && !b.dataset.manual).map(b => b.value) },
            'Saved. Their videos appear under Channels → YouTube.'), true).classList.add('ytSave');
        button(actions, 'Refresh subscriptions', () => change(body, note, 'POST', 'YouTube/me/google/refresh', {}, 'Subscriptions re-read.'));
        button(actions, 'Sign in again', () => signIn(section, body, note));
        button(actions, 'Disconnect', () => {
            if (window.confirm('Disconnect Google? The creators you chose from your subscriptions are removed.')) {
                change(body, note, 'DELETE', 'YouTube/me/google', undefined, 'Google is disconnected.');
            }
        }).classList.add('ytDisconnect');
    }

    // ── before a video plays ────────────────────────────────────────────
    // The player's request for what to play is held back until the video is ready, so that a download can be shown
    // (and given up) without one request having to stay open for as long as it takes.

    const PLAYBACK = /\/Items\/([0-9a-f]{32}|[0-9a-f-]{36})\/PlaybackInfo(?:\?|$)/i;
    const pause = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));
    const waits = new Map();

    const playbackItem = (method, url) => String(method || 'GET').toUpperCase() === 'POST' && window.ApiClient?.getCurrentUserId()
        ? PLAYBACK.exec(String(url))?.[1] || null
        : null;

    function progressPanel(cancel) {
        const box = element('div', document.body, null,
            'position:fixed;left:50%;bottom:12vh;transform:translateX(-50%);z-index:2147483000;width:min(30em,90vw);box-sizing:border-box;padding:1.1em 1.3em;border-radius:.7em;background:rgba(24,24,26,.96);color:#eee;box-shadow:0 .5em 2em rgba(0,0,0,.6);');
        box.className = 'ytProgress';
        box.setAttribute('role', 'status');
        const title = element('div', box, '', 'font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;');
        const line = element('div', box, 'Checking the video…', 'margin:.35em 0 .6em;font-size:.92em;opacity:.8;');
        const bar = element('progress', box, null, 'display:block;width:100%;height:.7em;accent-color:#00a4dc;');
        bar.max = 1;
        const stop = button(box, 'Cancel', cancel);
        stop.classList.add('ytCancel');
        stop.style.margin = '.8em 0 0';
        return {
            update(state) {
                title.textContent = state.title || '';
                if (state.state !== 'downloading') return;
                const known = typeof state.fraction === 'number' && state.stage === 'downloading';
                line.textContent = state.stage === 'waiting' ? 'Waiting to download…'
                    : state.stage === 'finishing' ? 'Finishing the download…'
                        : `Downloading before playing…${known ? ` ${Math.round(state.fraction * 100)}%` : ''}`;
                if (known) bar.value = state.fraction;
                else bar.removeAttribute('value');
            },
            fail(message) {
                line.textContent = message || 'The video could not be made ready.';
                bar.remove();
                stop.remove();
                setTimeout(() => box.remove(), 8000);
            },
            remove: () => box.remove(),
        };
    }

    /** Waits until an item can be played; false when the viewer gave up. Anything unexpected lets the player go on. */
    async function makeReady(itemId) {
        const path = `YouTube/me/play/${itemId}`;
        let cancelled = false;
        let panel = null;
        let state;
        try {
            state = await call('POST', path);
            const began = Date.now();
            for (let wait = 250; !cancelled && (state.state === 'checking' || state.state === 'downloading'); wait = 700) {
                if (!panel && (state.state === 'downloading' || Date.now() - began > 1500)) panel = progressPanel(() => { cancelled = true; });
                panel?.update(state);
                await pause(wait);
                if (!cancelled) state = await call('GET', path);
            }
        } catch {
            panel?.remove();
            return true;
        }
        if (cancelled) {
            panel.remove();
            // told first, so that the request let go below finds the download given up
            await call('DELETE', path).catch(() => null);
            return false;
        }
        if (state.state === 'failed') (panel || progressPanel(() => null)).fail(state.message);
        else panel?.remove();
        return true;
    }

    // one wait for an item, however many requests ask for it
    function ready(itemId) {
        if (!waits.has(itemId)) waits.set(itemId, makeReady(itemId).finally(() => waits.delete(itemId)));
        return waits.get(itemId);
    }

    // what a request has to wait for before it is sent; null for nearly all
    function gate(method, url) {
        const playing = playbackItem(method, url);
        if (playing) return () => ready(playing);
        const looked = infoItem(method, url);
        if (!looked) return null;
        infoAskedUntil = 0;
        return () => collect(looked).then(() => true);
    }

    function holdRequests() {
        const open = XMLHttpRequest.prototype.open;
        const send = XMLHttpRequest.prototype.send;
        const abort = XMLHttpRequest.prototype.abort;
        XMLHttpRequest.prototype.open = function (method, url, ...rest) {
            this.youTubeGate = rest[0] === false ? null : gate(method, url);
            this.youTubeAborted = false;
            return open.call(this, method, url, ...rest);
        };
        XMLHttpRequest.prototype.send = function (body) {
            if (!this.youTubeGate) return send.call(this, body);
            this.youTubeGate().then(go => {
                if (this.youTubeAborted) return;
                send.call(this, body);
                if (!go) this.abort();
            });
            return undefined;
        };
        XMLHttpRequest.prototype.abort = function () {
            this.youTubeAborted = true;
            return abort.call(this);
        };
        const request = window.fetch;
        window.fetch = async function (input, options) {
            const wait = gate(options?.method || input?.method, input?.url || input);
            if (wait && !await wait()) throw new DOMException('Playback was cancelled', 'AbortError');
            return request.call(window, input, options);
        };
    }

    /** A line at the bottom of the screen that goes by itself. */
    function notice(text) {
        document.querySelector('.ytNotice')?.remove();
        const box = element('div', document.body, text,
            'position:fixed;left:50%;bottom:5vh;transform:translateX(-50%);z-index:2147483000;max-width:min(36em,90vw);box-sizing:border-box;padding:.8em 1.2em;border-radius:.6em;background:rgba(24,24,26,.96);color:#eee;box-shadow:0 .5em 2em rgba(0,0,0,.6);');
        box.className = 'ytNotice';
        box.setAttribute('role', 'status');
        setTimeout(() => box.remove(), 6000);
    }

    // ── before Media Info is shown ──────────────────────────────────────
    // Jellyfin Web asks for the item when "Media Info" is picked in its menu. That request is held back until the video
    // has been checked, so that the first look shows what there is; Jellyfin's spinner turns meanwhile.

    const ITEM = /\/Items\/([0-9a-f]{32}|[0-9a-f-]{36})(?:\?|$)/i;
    const INFO_WAIT = 25000;   // then the dialog shows what there is, and the check goes on
    let infoAskedUntil = 0;

    document.addEventListener('click', event => {
        if (event.target.closest?.('[data-id="moremediainfo"]')) infoAskedUntil = Date.now() + 10000;
    }, true);

    const infoItem = (method, url) => Date.now() < infoAskedUntil && String(method || 'GET').toUpperCase() === 'GET'
        && window.ApiClient?.getCurrentUserId() ? ITEM.exec(String(url))?.[1] || null : null;

    async function collect(itemId) {
        try {
            const answer = await Promise.race([call('POST', `YouTube/me/info/${itemId}`), pause(INFO_WAIT).then(() => null)]);
            if (answer?.state === 'failed') notice(`Media info could not be collected: ${answer.message}`);
        } catch {
            // the dialog shows what there is
        }
    }

    holdRequests();

    // the item whose page is shown
    function shownItem() {
        const [path, query] = window.location.hash.split('?');
        return /^#!?\/details/.test(path) ? new URLSearchParams(query).get('id') : null;
    }

    const shownPage = () => document.querySelector('#itemDetailPage:not(.hide)');

    // ── an administrator's download button ──────────────────────────────
    // Beside Play on a video's page: downloads it to the server, whether or not it could be streamed.

    let admin = null;   // the signed-in user, and whether they are an administrator
    let download = null;   // the button of the page shown now

    function administrator() {
        const user = window.ApiClient?.getCurrentUserId();
        if (!user) return null;
        if (admin?.user !== user) {
            const asked = admin = { user, yes: false };
            ApiClient.getCurrentUser().then(me => { asked.yes = !!me?.Policy?.IsAdministrator; }).catch(() => null);
        }
        return admin.yes ? user : null;
    }

    const size = bytes => bytes >= 1e9 ? `${(bytes / 1e9).toFixed(1)} GB` : `${Math.max(1, Math.round(bytes / 1e6))} MB`;
    const percent = state => typeof state.fraction === 'number' && state.stage === 'downloading' ? `${Math.round(state.fraction * 100)}%` : '';

    function describe(state) {
        if (state.state === 'running') {
            if (state.stage === 'finishing') return 'Finishing the download…';
            return state.stage === 'waiting' ? 'Waiting to download…' : `Downloading to the server… ${percent(state)}`.trim();
        }
        if (state.state === 'yes') return `Downloaded to the server (${state.quality}p, ${size(state.size)})`;
        if (state.state === 'failed') return `The download failed: ${state.error}. Press to try again`;
        return state.reason ? `Cannot download: ${state.reason}` : 'Download to the server';
    }

    function paint(entry) {
        if (!entry.button) return;
        const icon = { running: 'downloading', yes: 'download_done', failed: 'error_outline' }[entry.state.state] || 'get_app';
        entry.icon.className = `material-icons detailButton-icon ${icon}`;
        entry.percent.textContent = entry.state.state === 'running' ? percent(entry.state) : '';
        entry.button.title = describe(entry.state);
        entry.button.setAttribute('aria-label', entry.button.title);
        entry.button.style.opacity = entry.state.state === 'no' && !entry.state.canDownload ? '.45' : '';
    }

    function makeButton(entry) {
        const node = document.createElement('button');
        node.type = 'button';
        node.className = 'button-flat detailButton emby-button btnYouTubeDownload';
        const content = element('div', node);
        content.className = 'detailButton-content';
        entry.icon = element('span', content);
        entry.icon.setAttribute('aria-hidden', 'true');
        entry.percent = element('span', content, '', 'font-size:.75em;margin-left:.3em;');
        node.addEventListener('click', () => press(entry));
        return node;
    }

    async function look(entry) {
        entry.asking = true;
        try {
            entry.state = await call('GET', entry.path);
        } catch {
            // asked again in a while
        }
        entry.asking = false;
        const state = entry.state?.state;
        entry.due = state === 'other' ? Infinity : Date.now() + (state === 'running' ? 1000 : 10000);
        paint(entry);
    }

    async function press(entry) {
        const { state } = entry;
        if (state.state === 'running' || state.state === 'yes' || (state.state === 'no' && !state.canDownload)) {
            notice(describe(state));
            return;
        }
        if (entry.sending) return;
        entry.sending = true;
        try {
            entry.state = await call('POST', entry.path);
            paint(entry);
            notice('Downloading to the server. You can leave this page.');
            entry.due = Date.now() + 1000;
        } catch (error) {
            notice(error.message);
        }
        entry.sending = false;
    }

    function addDownload() {
        const user = administrator();
        const item = user && shownItem();
        if (download && (download.item !== item || download.user !== user)) {
            download.button?.remove();
            download = null;
        }
        const play = item && shownPage()?.querySelector('.mainDetailButtons .btnPlay');
        if (!play) return;
        download = download || { item, user, path: `YouTube/admin/items/${item}/download`, due: 0 };
        if (!download.asking && !download.sending && Date.now() >= download.due) look(download);
        if (!download.state || download.state.state === 'other') return;
        if (!download.button) {
            download.button = makeButton(download);
            paint(download);
        }
        if (play.nextElementSibling !== download.button) play.after(download.button);
    }

    // ── the day a video came out ────────────────────────────────────────
    // Jellyfin has only the year to show under a card and on an item's page. For this plugin's videos it is written out.

    const YEAR = /^(19|20)\d\d$/;
    const dates = new Map();   // item id → what the plugin said; without a date: not one of ours
    let datesOf = null;
    let looking = false;

    // where a year stands now, or stood before we wrote over it, with the item it belongs to
    function yearNodes() {
        const found = [];
        const item = shownItem();
        if (item) shownPage()?.querySelectorAll('.itemMiscInfo .mediaInfoItem').forEach(node => found.push([node, item]));
        document.querySelectorAll('[data-id] .cardText-secondary, .listItem[data-id] .mediaInfoItem').forEach(node => {
            found.push([node.querySelector('bdi') || node, node.closest('[data-id]').getAttribute('data-id')]);
        });
        return found.filter(([node, id]) => /^[0-9a-f]{32}$/i.test(id || '') && !node.firstElementChild
            && (YEAR.test(node.textContent.trim()) || node.dataset.youTubeDate === id));
    }

    function written({ date, exact }) {
        const day = new Date(date);
        if (!date || Number.isNaN(day.getTime())) return null;
        if (exact) return day.toLocaleDateString(undefined, { day: 'numeric', month: 'short', year: 'numeric' });
        // a listing's date is rounded ("3 months ago"): the month is as much as it says, and for old videos less
        return Date.now() - day.getTime() < 365 * 864e5 ? `about ${day.toLocaleDateString(undefined, { month: 'short', year: 'numeric' })}` : null;
    }

    async function lookUp(ids) {
        looking = true;
        const later = Date.now() + 60000;
        try {
            const answer = await call('POST', 'YouTube/me/dates', { Ids: ids });
            // an exact date stays; a rounded one gives way once the video has been checked
            ids.forEach(id => dates.set(id, answer[id] ? { ...answer[id], again: answer[id].exact ? Infinity : later } : { again: Infinity }));
        } catch {
            ids.forEach(id => dates.set(id, { ...dates.get(id), again: later }));
        }
        looking = false;
    }

    function writeDates() {
        const user = window.ApiClient?.getCurrentUserId();
        if (!user) return;
        if (datesOf !== user) {
            dates.clear();
            datesOf = user;
        }
        const wanted = new Set();
        for (const [node, id] of yearNodes()) {
            const known = dates.get(id);
            if (!known || Date.now() >= known.again) wanted.add(id);
            const text = known && written(known);
            if (text && node.textContent !== text) {
                node.dataset.youTubeDate = id;
                node.textContent = text;
            }
        }
        if (wanted.size && !looking) lookUp([...wanted].slice(0, 100));
    }

    // The entry in the user's own settings menu
    function addEntry() {
        const page = document.querySelector('#myPreferencesMenuPage:not(.hide)');
        const anchor = page?.querySelector('.lnkSubtitlePreferences');
        if (!anchor || page.querySelector('.lnkYouTubePlugin')) return;
        const shownUser = new URLSearchParams(window.location.hash.split('?')[1] || '').get('userId');
        if (shownUser && shownUser.replace(/-/g, '') !== ApiClient.getCurrentUserId()?.replace(/-/g, '')) return;
        // a link like the entries around it: a button would bring the browser's own light background
        const link = document.createElement('a');
        link.href = '#';
        link.className = 'lnkYouTubePlugin listItem-border emby-button';
        link.style.cssText = 'display:block;margin:0;padding:0;';
        const item = element('div', link);
        item.className = 'listItem';
        element('span', item).className = 'material-icons listItemIcon listItemIcon-transparent smart_display';
        const text = element('div', item);
        text.className = 'listItemBody';
        element('div', text, 'YouTube').className = 'listItemBodyText';
        link.addEventListener('click', event => {
            event.preventDefault();
            open();
        });
        anchor.after(link);
    }

    setInterval(() => {
        addEntry();
        addDownload();
        writeDates();
        if (overlay && !window.ApiClient?.getCurrentUserId()) close();   // signed out
    }, 300);
})();
