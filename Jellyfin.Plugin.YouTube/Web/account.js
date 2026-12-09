// "YouTube" in a user's settings: search for channels to follow, or follow creators by their address. In the player: a progress bar while a video is downloaded before it plays. On the pages: the
// day a video came out, its Media Info collected when asked for, and a button that downloads it to the server: in the
// quality picked by those an administrator let pick, else in the automatic quality; and stops the download.
// Everything goes through the plugin with the user's own Jellyfin login; text is only ever set as text.
(() => {
    'use strict';
    if (window.youTubePluginAccount) return;
    window.youTubePluginAccount = true;
    // for the folder pages' script, whose "Manage Channels" opens the same dialog as the entry in the user's settings
    window.youTubePlugin = { manage: after => open(after) };

    let overlay = null;
    let collection = 'YouTube';   // what the collection is called here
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

    let changed = false;   // whether something was changed since the dialog opened
    let closed = null;   // told so when it closes

    function close() {
        stopPolling();
        overlay?.remove();
        overlay = null;
        const tell = closed;
        closed = null;
        tell?.(changed);
    }

    // after: called when the dialog closes, with whether anything was changed
    function open(after) {
        close();
        changed = false;
        found = null;
        closed = typeof after === 'function' ? after : null;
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
            changed = true;
            note.textContent = done;
            show(body, note, answer);
        } catch (error) {
            note.textContent = error.message;
            controls.forEach(n => { n.disabled = false; });
        }
    }

    let found = null;   // the channels of the last search, kept while following from them

    function show(body, note, me) {
        collection = me.collection || collection;
        body.textContent = '';
        searching(body, note, me);
        followed(body, note, me);
    }

    const subscribers = count => typeof count !== 'number' ? ''
        : `${new Intl.NumberFormat(undefined, { notation: 'compact', maximumFractionDigits: 1 }).format(count)} subscribers`;

    // channels to follow, found by words; "@name" follows that channel at once
    function searching(body, note, me) {
        const section = element('div', body);
        section.className = 'ytSearch';
        element('h3', section, 'Search channels');
        const form = element('form', section, null, 'display:flex;gap:.6em;align-items:center;flex-wrap:wrap;');
        const input = element('input', form, null, 'flex:1;min-width:14em;padding:.6em;box-sizing:border-box;');
        input.type = 'search';
        input.className = 'ytQuery';
        input.maxLength = 300;
        input.placeholder = me.search.enabled ? 'Channel name, @name or channel address' : '@name or channel address to follow';
        input.value = found?.query || '';
        button(form, 'Search', () => form.requestSubmit(), true).classList.add('ytFind');
        form.addEventListener('submit', async event => {
            event.preventDefault();
            const query = input.value.trim();
            if (!query) return;
            const controls = [...body.querySelectorAll('button,input')].filter(n => !n.disabled);
            controls.forEach(n => { n.disabled = true; });
            note.textContent = 'Asking YouTube…';
            try {
                const answer = await call('POST', 'YouTube/me/creators/search', { Query: query });
                if (answer.added) {
                    changed = true;
                    found = null;
                    note.textContent = `Following ${answer.added}. Their videos appear under ${answer.me.collection || collection}.`;
                } else {
                    found = { query, channels: answer.channels };
                    note.textContent = answer.channels.length ? '' : 'YouTube found no channels for that.';
                }
                show(body, note, answer.me);
            } catch (error) {
                note.textContent = error.message;
                controls.forEach(n => { n.disabled = false; });
            }
        });

        if (found?.channels.length) {
            const list = element('div', section, null, 'max-height:45vh;overflow:auto;border:1px solid #444;border-radius:.3em;margin-top:.6em;');
            list.className = 'ytResults';
            const mine = new Set(me.creators.map(c => c.channelId));
            for (const channel of found.channels) {
                const row = element('div', list, null, 'display:flex;align-items:center;gap:.7em;padding:.5em .7em;');
                row.dataset.channel = channel.channelId;
                picture(row, channel.thumbnail);
                const text = element('div', row, null, 'flex:1;min-width:0;');
                element('div', text, channel.title);
                element('div', text, [channel.handle, subscribers(channel.followers)].filter(Boolean).join(' · '), 'font-size:.8em;opacity:.65;');
                if (channel.description) {
                    element('div', text, channel.description, 'font-size:.8em;opacity:.65;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;');
                }
                if (mine.has(channel.channelId)) {
                    element('span', row, 'Following', 'opacity:.65;flex:none;').className = 'ytFollowing';
                } else {
                    button(row, 'Follow', () => change(body, note, 'POST', 'YouTube/me/creators',
                        { Address: `https://www.youtube.com/channel/${channel.channelId}` },
                        `Following ${channel.title}. Their videos appear under ${collection}.`, 'Asking YouTube…'), true).classList.add('ytFollowHit');
                }
            }
        }
        if (me.search.searches > 0) {
            button(section, 'Delete all video searches', () => confirmClear(keep => change(body, note, 'DELETE',
                `YouTube/me/search${keep ? '?keepFavourites=true' : ''}`, undefined,
                keep ? 'Searches deleted; favourites kept.' : 'Searches deleted.'))).classList.add('ytClear');
        }
    }

    // over the dialog: what to delete, if anything
    function confirmClear(chosen) {
        const shade = element('div', overlay, null,
            'position:fixed;inset:0;z-index:1;background:rgba(0,0,0,.6);display:flex;align-items:center;justify-content:center;padding:3vw;');
        shade.className = 'ytConfirm';
        const box = element('div', shade, null, 'background:#2a2a2a;border-radius:.5em;width:min(30em,100%);padding:1.4em;box-sizing:border-box;');
        box.setAttribute('role', 'alertdialog');
        box.setAttribute('aria-label', 'Delete all video searches?');
        element('h3', box, 'Delete all video searches?', 'margin-top:0;');
        element('p', box, '“Keep favourited” keeps the videos and search folders you marked as a favourite; everything else under Recent searches goes.');
        const row = element('div', box, null, 'display:flex;flex-wrap:wrap;justify-content:flex-end;');
        const answer = keep => {
            shade.remove();
            if (keep !== null) chosen(keep);
        };
        const cancel = button(row, 'Cancel', () => answer(null));
        cancel.classList.add('ytConfirmCancel');
        button(row, 'Keep favourited', () => answer(true), true).classList.add('ytConfirmKeep');
        const all = button(row, 'Delete all', () => answer(false));
        all.classList.add('ytConfirmAll');
        all.style.background = '#a12622';
        shade.addEventListener('keydown', event => {
            if (event.key === 'Escape') answer(null);
        });
        cancel.focus();
    }

    function followed(body, note, me) {
        element('h3', body, `Creators you follow (${me.creators.length} of ${me.limit})`);
        const list = element('div', body, null, 'margin-top:.6em;');
        list.className = 'ytCreators';
        for (const creator of me.creators) {
            const row = element('div', list, null, 'display:flex;align-items:center;gap:.7em;padding:.3em 0;');
            picture(row, creator.thumbnail);
            const text = element('div', row, null, 'flex:1;');
            element('div', text, creator.title);
            element('div', text, creator.status, 'font-size:.8em;opacity:.65;');
            button(row, 'Remove', () => change(body, note, 'DELETE', `YouTube/me/creators/${encodeURIComponent(creator.channelId)}`,
                undefined, `${creator.title} removed.`)).classList.add('ytRemove');
        }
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

    // ── the download button ─────────────────────────────────────────────
    // Beside Play on a video's page: downloads it to the server, whether or not it could be streamed.

    // Whether the signed-in user may use the plugin; asked again every half minute, so that a change of the settings reaches an open page
    let access = null;

    function allowed() {
        const user = window.ApiClient?.getCurrentUserId();
        if (!user) return false;
        if (access?.user !== user || Date.now() >= access.until) {
            const asked = { user, yes: access?.user === user ? access.yes : false, until: Date.now() + 30000 };
            access = asked;
            call('GET', 'YouTube/me/access').then(answer => { asked.yes = answer?.allowed === true; }).catch(() => { asked.yes = false; });
        }
        return access.yes;
    }

    let download = null;   // the button of the page shown now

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

    // ── the dialogs of that button ──────────────────────────────────────

    let dialog = null;   // the one open now

    function closeDialog() {
        if (!dialog) return;
        document.removeEventListener('keydown', dialog.key, true);
        dialog.overlay.remove();
        dialog = null;
    }

    function openDialog(entry, heading) {
        closeDialog();
        const overlay = element('div', document.body, null,
            'position:fixed;inset:0;z-index:10000;background:rgba(0,0,0,.65);display:flex;justify-content:center;align-items:center;padding:3vh 3vw;box-sizing:border-box;');
        overlay.className = 'ytDialog';
        const box = element('div', overlay, null,
            'background:#202020;color:#eee;border-radius:.7em;width:min(28em,100%);max-height:100%;display:flex;flex-direction:column;padding:1.2em 1.3em;box-sizing:border-box;box-shadow:0 .5em 2em rgba(0,0,0,.6);');
        box.setAttribute('role', 'dialog');
        box.setAttribute('aria-modal', 'true');
        box.setAttribute('aria-label', heading);
        element('h3', box, heading, 'margin:0 0 .5em;');
        const line = element('p', box, '', 'margin:0 0 .7em;');
        const body = element('div', box, null, 'overflow:auto;min-height:0;');
        const actions = element('div', box, null, 'display:flex;justify-content:flex-end;flex-wrap:wrap;margin-top:.8em;');
        button(actions, 'Close', closeDialog).classList.add('ytClose');
        const key = event => {
            if (event.key !== 'Escape') return;
            event.preventDefault();
            event.stopPropagation();
            closeDialog();
        };
        document.addEventListener('keydown', key, true);
        overlay.addEventListener('click', event => {
            if (event.target === overlay) closeDialog();
        });
        dialog = { entry, overlay, line, body, actions, key };
        actions.firstChild.focus();
        return dialog;
    }

    const FORMATS = { h264: 'H.264', vp9: 'VP9', av1: 'AV1' };
    const named = file => `${file.quality}p ${FORMATS[file.codec] || ''}${file.fps ? ` ${file.fps} fps` : ''}`.trim();
    const described = option => [
        `${option.quality}p`, FORMATS[option.codec] || option.codec, option.fps ? `${option.fps} fps` : '', option.hdr ? 'HDR' : '',
        option.size ? `about ${size(option.size)}` : '',
    ].filter(Boolean).join(' · ');

    /** Starts a download: in the format picked, or without one as the server's settings say. */
    async function start(entry, option) {
        if (entry.sending) return;
        entry.sending = true;
        closeDialog();
        try {
            const query = option ? `?quality=${option.quality}&codec=${encodeURIComponent(option.codec)}&highFps=${option.highFps}` : '';
            entry.state = await call('POST', entry.path + query);
            paint(entry);
            notice(option ? 'Downloading to the server. You can leave this page.' : 'Downloading to the server in the automatic quality. You can leave this page.');
            entry.due = Date.now() + 1000;
        } catch (error) {
            notice(error.message);
        }
        entry.sending = false;
    }

    function choice(parent, title, detail, action) {
        const node = button(parent, '', action);
        node.style.cssText = 'display:block;width:100%;margin:0 0 .4em;padding:.6em .9em;text-align:left;';
        element('div', node, title);
        if (detail) element('div', node, detail, 'font-size:.8em;font-weight:400;opacity:.7;');
        return node;
    }

    async function chooseDialog(entry) {
        const shown = openDialog(entry, 'Download to the server');
        const here = entry.state.files || [];
        shown.line.textContent = here.length ? `On the server: ${here.map(file => `${named(file)} (${size(file.size)})`).join(', ')}` : '';
        // nothing to be automatic about when there is a copy already
        let automatic = null;
        if (entry.state.state !== 'yes') {
            automatic = choice(shown.body, 'Automatic', 'The quality and format the settings ask for', () => start(entry));
            automatic.classList.add('ytAutomatic');
        }
        const status = element('div', shown.body, 'Looking up what there is…', 'padding:.4em 0;opacity:.75;');
        let answer;
        try {
            answer = await call('GET', `${entry.path}/options`);
        } catch (error) {
            if (dialog === shown) status.textContent = error.message;
            return;
        }
        if (dialog !== shown) return;   // closed meanwhile
        const hidden = answer.hidden ? `${answer.hidden} more not allowed by the download settings.` : '';
        if (automatic) {
            automatic.lastChild.textContent = answer.automatic ? `Takes ${described(answer.automatic)}` : 'Nothing fits the download settings';
            automatic.disabled = !answer.automatic;
        }
        status.textContent = answer.options.length ? '' : `Nothing can be picked. ${hidden}`.trim();
        if (!answer.options.length) return;
        status.remove();
        for (const option of answer.options) {
            const detail = option.downloaded ? 'Already on the server' : [
                option.replaces ? `Replaces the ${named({ ...option.replaces, quality: option.quality })} copy` : '',
                option.transcodes ? 'Some players need it transcoded' : '',
            ].filter(Boolean).join(' · ');
            const node = choice(shown.body, described(option), detail, () => start(entry, option));
            node.classList.add('ytOption');
            node.dataset.quality = option.quality;
            node.dataset.codec = option.codec;
            node.dataset.fps = option.fps || '';
            if (option.downloaded) {
                node.disabled = true;
                node.style.opacity = '.5';
            }
        }
        if (hidden) element('div', shown.body, hidden, 'padding:.4em 0;font-size:.85em;opacity:.65;');
    }

    function stopDialog(entry) {
        const shown = openDialog(entry, 'Downloading');
        shown.line.textContent = describe(entry.state);
        shown.stop = button(shown.actions, 'Stop', async () => {
            shown.stop.disabled = true;
            try {
                entry.state = await call('DELETE', entry.path);
                entry.due = Date.now() + 1000;
                paint(entry);
                closeDialog();
                // somebody else may want it too: it goes on for them
                notice(entry.state.state === 'running' ? 'The download goes on: somebody else wants it.' : 'Download stopped.');
            } catch (error) {
                shown.line.textContent = error.message;
                shown.stop.disabled = false;
            }
        }, true);
        shown.stop.classList.add('ytStop');
    }

    function paint(entry) {
        // the progress in an open "Downloading" dialog; once it has ended there is nothing left to stop
        if (dialog?.stop && dialog.entry === entry) {
            dialog.line.textContent = describe(entry.state);
            if (entry.state.state !== 'running') dialog.stop.remove();
        }
        if (!entry.button) return;
        const icon = { running: 'downloading', yes: 'download_done', failed: 'error_outline' }[entry.state.state] || 'get_app';
        entry.icon.className = `material-icons detailButton-icon ${icon}`;
        entry.percent.textContent = entry.state.state === 'running' ? percent(entry.state) : '';
        const more = entry.state.state === 'running' ? '. Press to stop'
            : entry.state.state === 'yes' && !entry.state.reason && entry.state.canChoose ? '. Press for other qualities' : '';
        entry.button.title = describe(entry.state) + more;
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
        const before = entry.state?.state;
        const had = copies(entry.state);
        try {
            entry.state = await call('GET', entry.path);
            // another quality failed beside the copy that is there: the button alone would not tell
            if (before === 'running' && entry.state.state === 'yes' && entry.state.error) notice(`The download failed: ${entry.state.error}`);
        } catch {
            // asked again in a while
        }
        entry.asking = false;
        const state = entry.state?.state;
        entry.due = state === 'other' ? Infinity : Date.now() + (state === 'running' ? 1000 : 10000);
        paint(entry);
        // a copy has come or gone, so the versions and tracks the page lists are no longer right
        if (had !== undefined && download === entry && copies(entry.state) !== had) reloadPage();
    }

    const copies = state => state?.files && JSON.stringify(state.files);

    // Jellyfin Web loads an item again only when its page is shown anew: the page is told it was left and has come back
    function reloadPage() {
        const page = shownPage();
        if (!page) return;
        // the track lists are drawn only when the version picked changes, and its id stays the same: none is picked now
        page.querySelector('.selectSource')?.replaceChildren();
        page.dispatchEvent(new CustomEvent('viewbeforehide', { detail: {} }));
        page.dispatchEvent(new CustomEvent('viewshow', { detail: { isRestored: false } }));
    }

    function press(entry) {
        const { state } = entry;
        if (state.state === 'running') stopDialog(entry);
        // downloading is switched off: only why is left to say
        else if (state.reason) notice(describe(state));
        // no quality to choose: a copy is there, or the automatic download starts without a question
        else if (!state.canChoose) {
            if (state.state === 'yes') notice(describe(state));
            else start(entry);
        } else chooseDialog(entry);
    }

    function addDownload() {
        const user = allowed() ? window.ApiClient?.getCurrentUserId() : null;
        const item = user && shownItem();
        if (download && (download.item !== item || download.user !== user)) {
            closeDialog();
            download.button?.remove();
            download = null;
        }
        const play = item && shownPage()?.querySelector('.mainDetailButtons .btnPlay');
        if (!play) return;
        download = download || { item, user, path: `YouTube/me/items/${item}/download`, due: 0 };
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
        if (!user || !allowed()) return;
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
        if (!anchor) return;
        // taken away when the user is not (or no longer) let in
        if (!allowed()) {
            page.querySelector('.lnkYouTubePlugin')?.remove();
            return;
        }
        if (page.querySelector('.lnkYouTubePlugin')) return;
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
