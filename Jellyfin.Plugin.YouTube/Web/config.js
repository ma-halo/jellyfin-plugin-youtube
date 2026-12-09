// The plugin's settings page. Everything that came from YouTube or from a user is only ever set as text.
const ID = 'fc085f5e-2939-46ac-9323-a90c81d7d5bf';

export default function (view) {
    'use strict';
    const $ = selector => view.querySelector(selector);
    const all = selector => [...view.querySelectorAll(selector)];
    const dock = $('.yt-dock');
    const editor = $('.ytEditor');
    let tab = 'overview';
    let timer = null;
    let editing = null;
    let backupParts = [];
    let backupLoaded = false;

    const element = (tag, parent, text, className) => {
        const node = parent.appendChild(document.createElement(tag));
        if (text !== undefined && text !== null) node.textContent = text;
        if (className) node.className = className;
        return node;
    };

    const icon = (parent, name) => {
        const node = element('span', parent, name, 'material-icons');
        node.setAttribute('aria-hidden', 'true');
    };

    const button = (parent, label, iconName, action, kind) => {
        const node = element('button', parent, null, 'yt-btn' + (kind ? ' ' + kind : ''));
        node.type = 'button';
        if (iconName) icon(node, iconName);
        node.appendChild(document.createTextNode(label));
        node.addEventListener('click', action);
        return node;
    };

    async function api(method, path, body) {
        const options = { type: method, url: ApiClient.getUrl('YouTube/admin/' + path), dataType: 'json' };
        if (body !== undefined) Object.assign(options, { data: JSON.stringify(body), contentType: 'application/json' });
        try {
            return await ApiClient.ajax(options);
        } catch (response) {
            const answer = await response?.json?.().catch(() => null);
            throw new Error(answer?.detail || 'The request failed: see the server log.');
        }
    }

    const size = bytes => bytes >= 1e9 ? (bytes / 1e9).toFixed(1) + ' GB' : Math.max(0, Math.round(bytes / 1e6)) + ' MB';
    const quality = value => value + 'p';

    function table(parent, headings) {
        const node = element('table', parent);
        const head = element('tr', element('thead', node));
        for (const heading of headings) element('th', head, heading);
        return element('tbody', node);
    }

    // Jellyfin has "overflow: hidden" around plugin pages, which stops a sticky header from sticking. "clip" cuts off
    // the same without doing that. Put back when the page is left.
    let clipped = [];
    function unclip() {
        for (let node = $('.yt-header').parentElement; node && node !== document.body; node = node.parentElement) {
            if (getComputedStyle(node).overflow !== 'hidden') continue;
            clipped.push([node, node.style.overflow]);
            node.style.overflow = 'clip';
        }
    }

    function reclip() {
        for (const [node, before] of clipped) node.style.overflow = before;
        clipped = [];
    }

    // ── tabs ────────────────────────────────────────────────────────────

    function show(name) {
        tab = name;
        for (const node of all('.yt-tab')) node.setAttribute('aria-selected', String(node.dataset.tab === name));
        for (const node of all('.yt-panel')) node.classList.toggle('is-active', node.dataset.panel === name);
        // only the tabs with settings have something to save
        dock.classList.toggle('is-shown', ['playback', 'downloads', 'library', 'users'].includes(name) || dock.classList.contains('is-dirty'));
        clearTimeout(timer);
        damaged();
        if (name === 'overview') status();
        if (name === 'videos') videos();
        if (name === 'downloads') downloads();
        if (name === 'library') globals();
        if (name === 'users') users();
        if (name === 'network') network();
        if (name === 'backup') backup();
    }

    // ── damaged files ───────────────────────────────────────────────────

    let broken = [];

    function showDamaged(list) {
        broken = list;
        $('.ytDamaged').hidden = !list.length;
        const box = $('.ytDamagedList');
        box.textContent = '';
        for (const file of list) {
            const line = element('div', box, null, 'yt-row');
            line.dataset.file = file.file;
            const label = element('div', line, null, 'yt-label');
            element('b', label, file.name);
            element('span', label, file.effect);
            element('span', label, file.problem.charAt(0).toUpperCase() + file.problem.slice(1) + ': ').appendChild(document.createElement('code')).textContent = file.file;
            if (file.copyFrom) element('span', label, 'A copy saved ' + clock(file.copyFrom) + ' can be restored.');
            const actions = element('div', line, null, 'yt-actions');
            if (file.copyFrom) button(actions, 'Restore', 'restore', () => restoreDamaged(file), 'is-primary ytDamagedRestore');
            button(actions, 'Delete', 'delete', () => removeDamaged(file.file), 'is-danger ytDamagedDelete');
        }
    }

    async function damaged() {
        try {
            showDamaged(await api('GET', 'damaged'));
        } catch (error) {
            $('.ytDamagedNote').textContent = error.message;
        }
    }

    async function restoreDamaged(file) {
        if (!window.confirm('Put back the copy of ' + file.file + ' saved ' + clock(file.copyFrom) + '?')) return;
        $('.ytDamagedNote').textContent = '';
        try {
            showDamaged(await api('POST', 'damaged/restore?file=' + encodeURIComponent(file.file)));
        } catch (error) {
            $('.ytDamagedNote').textContent = error.message;
            return;
        }
        // settings that came back are shown as they are now
        if (!file.file.includes('/') || file.file.startsWith('settings/')) await settings();
        show(tab);
    }

    async function removeDamaged(file) {
        const found = broken.find(d => d.file === file);
        if (!window.confirm('Delete ' + (found ? found.name.charAt(0).toLowerCase() + found.name.slice(1) : file) + '? What the file held is lost.')) return;
        $('.ytDamagedNote').textContent = '';
        try {
            showDamaged(await api('DELETE', 'damaged?file=' + encodeURIComponent(file)));
        } catch (error) {
            $('.ytDamagedNote').textContent = error.message;
            return;
        }
        // settings that were started afresh are shown as they are now
        if (found?.kind === 'settings') await settings();
        show(tab);
    }

    // ── overview ────────────────────────────────────────────────────────

    const stat = (name, text) => { $('[data-stat="' + name + '"]').textContent = text; };

    // the plugins that put our scripts into Jellyfin Web: installed, active, and holding our script
    function showWebPlugins(list) {
        const box = $('.ytWebPlugins');
        box.textContent = '';
        for (const plugin of list) {
            const line = element('div', box, null, 'yt-row');
            line.dataset.plugin = plugin.name;
            const label = element('div', line, null, 'yt-label');
            element('b', label, plugin.name + (plugin.version ? ' ' + plugin.version : ''));
            element('span', label, plugin.purpose);
            if (plugin.state === 'missing') {
                element('span', label, 'Add this repository under Dashboard → Plugins, install the plugin and restart Jellyfin: ')
                    .appendChild(document.createElement('code')).textContent = plugin.repository;
            } else if (plugin.state === 'inactive') {
                element('span', label, plugin.status === 'Restart' ? 'Restart Jellyfin to start it.'
                    : 'Jellyfin does not run it (' + plugin.status + '). See Dashboard → Plugins, then restart Jellyfin.');
            } else if (plugin.state === 'unregistered') {
                element('span', label, 'It runs, but did not take the YouTube script when the server started. Restart Jellyfin; if this stays, see the server log.');
            }
            const words = { ok: 'Active', missing: 'Not installed', inactive: 'Not active', unregistered: 'Not connected' };
            element('span', line, words[plugin.state], 'yt-badge ' + (plugin.state === 'ok' ? 'is-on' : 'is-off'));
        }
        $('.ytWebMissing').hidden = list.every(plugin => plugin.state === 'ok');
    }

    let takenNames = [];   // other plugins' collections: ours cannot be called the same

    function showStatus(state) {
        takenNames = state.takenNames || [];
        showWebPlugins(state.web);
        for (const [name, tool] of [['ytdlp', state.ytDlp], ['deno', state.deno]]) {
            stat(name, tool.path ? tool.version || 'Does not run' : 'Not installed');
            stat(name + '-where', tool.path ? (tool.installed ? 'Installed by this plugin' : tool.path) : '');
        }
        stat('creators', String(state.creators));
        stat('followers', 'by ' + state.users + ' user(s)');
        stat('downloads', state.downloads.count + ' · ' + size(state.downloads.bytes));
        stat('running', state.downloads.running ? state.downloads.running + ' downloading now' : state.downloads.folder);
        const net = state.network;
        stat('network', net.proxies ? net.proxies + (net.proxies === 1 ? ' proxy' : ' proxies') : net.proxiesDamaged ? 'No usable proxy' : 'Direct');
        const failed = [net.proxiesFailed ? net.proxiesFailed + ' proxy failed' : '', net.cookiesFailed ? net.cookiesFailed + ' cookie set(s) failed' : ''].filter(Boolean);
        stat('network-state', (net.cookies ? net.cookies + ' cookie set(s)' : 'no cookies') + (failed.length ? ' · ' + failed.join(', ') : ''));
        blocked(net.blocked);
        $('.ytOpenLog').setAttribute('href', state.log ? '#/dashboard/logs/' + encodeURIComponent(state.log) : '#/dashboard/logs');
        $('.ytLogName').textContent = state.log || 'Nothing written today.';
        const list = $('.ytProblems');
        list.textContent = '';
        for (const problem of state.problems) {
            const row = element('div', list, null, 'yt-row');
            const label = element('div', row, null, 'yt-label');
            element('b', label, problem.title);
            element('span', label, problem.error);
        }
        $('.ytProblemsCard').hidden = !state.problems.length;
    }

    async function status() {
        try {
            showStatus(await api('GET', 'status'));
        } catch (error) {
            $('.ytTools').textContent = error.message;
        }
    }

    $('.ytInstall').addEventListener('click', async event => {
        const control = event.currentTarget;
        const note = $('.ytTools');
        control.disabled = true;
        note.textContent = 'Downloading…';
        try {
            showStatus(await api('POST', 'tools'));
            note.textContent = 'yt-dlp and Deno are up to date.';
        } catch (error) {
            note.textContent = error.message;
        }
        control.disabled = false;
    });

    // ── backup ──────────────────────────────────────────────────────────

    const backupNote = () => $('.ytBackupNote');
    const backupImportNote = () => $('.ytBackupImportNote');

    const backupPicked = () => all('.ytBackupPart').filter(control => control.checked).map(control => control.value);

    function backupSummary() {
        if (!backupParts.length) {
            $('.ytBackupSummary').textContent = 'No parts available.';
            return;
        }

        const picked = backupPicked().length;
        const total = backupParts.length;
        $('.ytBackupSummary').textContent = picked + ' of ' + total + ' part(s) selected.';
    }

    function showBackupParts(parts) {
        const chosen = new Set(backupPicked());
        backupParts = parts;
        const box = $('.ytBackupParts');
        box.textContent = '';
        if (!parts.length) {
            element('div', box, 'Nothing can be backed up yet.', 'yt-empty');
            backupSummary();
            return;
        }

        for (const part of parts) {
            const row = element('label', box, null, 'yt-row');
            const label = element('span', row, null, 'yt-label');
            element('b', label, part.label);
            element('span', label, part.detail + ' · ' + part.count + ' item(s)');
            const toggle = element('span', row, null, 'yt-switch');
            const on = element('input', toggle, null, 'ytBackupPart');
            on.type = 'checkbox';
            on.value = part.id;
            on.checked = chosen.size ? chosen.has(part.id) : true;
            on.setAttribute('aria-label', part.label);
            on.addEventListener('change', backupSummary);
            element('i', toggle);
        }

        backupSummary();
    }

    async function backup(force) {
        if (backupLoaded && !force) return;
        const note = backupNote();
        note.textContent = 'Loading…';
        try {
            showBackupParts(await api('GET', 'backup/parts'));
            note.textContent = '';
            backupLoaded = true;
        } catch (error) {
            note.textContent = error.message;
            if (!backupParts.length) {
                const box = $('.ytBackupParts');
                box.textContent = '';
                element('div', box, error.message, 'yt-empty');
            }
        }
    }

    function backupSelect(allSelected) {
        for (const control of all('.ytBackupPart')) control.checked = allSelected;
        backupSummary();
    }

    async function backupFile() {
        const picked = $('.ytBackupFile').files[0];
        if (!picked) throw new Error('Choose a backup JSON file first.');
        if (picked.size > 20000000) throw new Error('That file is larger than 20 MB.');
        let parsed;
        try {
            parsed = JSON.parse(await picked.text());
        } catch (_error) {
            throw new Error('That file is not valid JSON.');
        }
        return { Name: picked.name, Data: parsed };
    }

    function backupOutcome(result) {
        const box = $('.ytBackupOutcome');
        box.textContent = '';
        if (!result) return;
        const opening = result.dryRun
            ? 'Review only: nothing was changed.'
            : 'Import done.';
        element('div', box, opening, 'yt-stack');
        if (result.warnings && result.warnings.length) {
            const warned = element('div', box, null, 'yt-stack');
            element('b', warned, 'Warnings');
            for (const warning of result.warnings) element('span', warned, warning);
        }
        for (const part of result.parts || []) {
            const line = element('div', box, null, 'yt-stack');
            element('b', line, part.label + ' · ' + part.count + ' in file');
            element('span', line, 'Added ' + part.added + ', updated ' + part.updated + ', unchanged ' + part.unchanged + ', skipped ' + part.skipped + '.');
            for (const message of part.messages || []) element('span', line, '• ' + message);
        }
    }

    function backupQuery(parts, existing, dryRun) {
        const query = new URLSearchParams();
        query.set('parts', parts.join(','));
        query.set('existing', existing);
        if (dryRun) query.set('dryRun', 'true');
        return query.toString();
    }

    function backupStamp() {
        const now = new Date();
        const two = n => String(n).padStart(2, '0');
        return now.getUTCFullYear() + two(now.getUTCMonth() + 1) + two(now.getUTCDate())
            + '-' + two(now.getUTCHours()) + two(now.getUTCMinutes()) + two(now.getUTCSeconds());
    }

    async function backupExport() {
        const note = backupNote();
        note.textContent = '';
        const parts = backupPicked();
        if (!parts.length) {
            note.textContent = 'Choose at least one part.';
            return;
        }
        const control = $('.ytBackupExport');
        control.disabled = true;
        note.textContent = 'Building backup…';
        try {
            const query = new URLSearchParams();
            query.set('parts', parts.join(','));
            // through ApiClient, which signs the request: a plain fetch is refused
            const response = await ApiClient.ajax({ type: 'GET', url: ApiClient.getUrl('YouTube/admin/backup?' + query) })
                .catch(failed => failed);
            if (!response?.ok) {
                const answer = await response?.json?.().catch(() => null);
                throw new Error(answer?.detail || 'The request failed: see the server log.');
            }
            const body = await response.text();
            const blob = new Blob([body], { type: 'application/json' });
            const url = URL.createObjectURL(blob);
            const download = document.createElement('a');
            download.href = url;
            download.download = 'youtube-backup-' + backupStamp() + '.json';
            document.body.appendChild(download);
            download.click();
            download.remove();
            setTimeout(() => URL.revokeObjectURL(url), 1000);
            note.textContent = 'Backup downloaded.';
        } catch (error) {
            note.textContent = error.message;
        }
        control.disabled = false;
    }

    async function backupImport(dryRun) {
        const parts = backupPicked();
        if (!parts.length) {
            backupImportNote().textContent = 'Choose at least one part.';
            return;
        }
        if (!dryRun && !window.confirm('Import the chosen parts now?')) return;
        backupImportNote().textContent = '';
        const controls = all('[data-panel="backup"] button, [data-panel="backup"] input, [data-panel="backup"] select').filter(control => !control.disabled);
        controls.forEach(control => { control.disabled = true; });
        backupImportNote().textContent = dryRun ? 'Reviewing…' : 'Importing…';
        try {
            const file = await backupFile();
            const result = await api('POST', 'backup/import?' + backupQuery(parts, $('.ytBackupExisting').value, dryRun), file.Data);
            backupOutcome(result);
            backupImportNote().textContent = (dryRun ? 'Review complete for ' : 'Imported ') + file.Name + '.';
            if (!dryRun) {
                await settings();
                backupLoaded = false;
                show(tab);
            }
        } catch (error) {
            backupImportNote().textContent = error.message;
        }
        controls.forEach(control => { control.disabled = false; });
    }

    $('.ytBackupRefresh').addEventListener('click', () => {
        backupLoaded = false;
        backup(true);
    });
    $('.ytBackupAll').addEventListener('click', () => backupSelect(true));
    $('.ytBackupNone').addEventListener('click', () => backupSelect(false));
    $('.ytBackupExport').addEventListener('click', backupExport);
    $('.ytBackupReview').addEventListener('click', () => backupImport(true));
    $('.ytBackupImport').addEventListener('click', () => backupImport(false));
    $('.ytBackupFile').addEventListener('change', () => {
        backupImportNote().textContent = '';
        backupOutcome(null);
    });

    // ── channels for everyone ───────────────────────────────────────────

    const globalNote = text => { $('.ytGlobalNote').textContent = text; };

    function showGlobals(state) {
        const box = $('.ytGlobalList');
        box.textContent = '';
        if (state.damaged) element('div', box, 'The file of these channels is damaged: see Damaged files at the top.', 'yt-empty');
        else if (!state.channels.length) element('div', box, 'No channel is shared with everyone yet.', 'yt-empty');
        for (const channel of state.channels) {
            const line = element('div', box, null, 'yt-creator ytGlobal');
            line.dataset.channel = channel.channelId;
            if (/^https:\/\//.test(channel.thumbnail || '')) {
                const image = element('img', line);
                image.src = channel.thumbnail;
                image.alt = '';
                image.referrerPolicy = 'no-referrer';
            }
            const label = element('div', line, null, 'yt-label');
            element('b', label, channel.title);
            const auto = channel.automatic;
            let words = channel.disabled ? 'Disabled' : channel.status;
            if (auto.wanted) words += ' · ' + auto.here + ' of ' + auto.wanted + ' downloaded';
            element('span', label, words);
            if (auto.problem) element('span', label, 'Not downloaded: ' + auto.problem);
            const path = 'channels/' + encodeURIComponent(channel.channelId);
            const downloading = element('label', line, 'Download most recent', 'ytGlobalDownload');
            const count = element('input', downloading, null, 'ytGlobalCount');
            count.type = 'number';
            count.min = '0';
            count.max = '200';
            count.placeholder = 'Default: ' + state.defaultDownload;
            count.value = channel.download ?? '';
            count.setAttribute('aria-label', 'Most recent videos of ' + channel.title + ' to download');
            const keep = () => changeGlobal('PUT', path + '/downloads', { Count: count.value === '' ? null : Number(count.value) },
                channel.title + ': saved.');
            count.addEventListener('change', keep);
            count.addEventListener('keydown', event => {
                if (event.key === 'Enter') {
                    event.preventDefault();   // not the settings form's to save
                    count.blur();
                }
            });
            const toggle = element('span', line, null, 'yt-switch');
            const on = element('input', toggle, null, 'ytGlobalOn');
            on.type = 'checkbox';
            on.checked = !channel.disabled;
            on.setAttribute('aria-label', 'Show ' + channel.title + ' to everyone');
            on.addEventListener('change', () => changeGlobal('PUT', path, { Disabled: !on.checked },
                channel.title + (on.checked ? ' enabled.' : ' disabled.')));
            element('i', toggle);
            button(line, 'Remove', 'delete', () => {
                if (window.confirm('Remove ' + channel.title + ' from the channels for everyone? Users who follow it themselves keep it.')) {
                    changeGlobal('DELETE', path, undefined, channel.title + ' removed.');
                }
            }, 'is-danger ytGlobalRemove');
        }
        if (!state.downloadsAllowed) element('div', box, 'Allow downloading is off on the Downloads tab: nothing is downloaded.', 'yt-empty');
        // a channel just added is read right away, and downloads take a while: show how it goes
        clearTimeout(timer);
        if (tab === 'library' && state.channels.some(c => !c.disabled && (c.status === 'Not read yet'
            || (c.automatic.here < c.automatic.wanted && !c.automatic.problem)))) timer = setTimeout(refreshGlobals, 5000);
    }

    // not over a number being typed
    function refreshGlobals() {
        if (document.activeElement?.classList.contains('ytGlobalCount')) timer = setTimeout(refreshGlobals, 5000);
        else globals();
    }

    async function globals() {
        try {
            showGlobals(await api('GET', 'channels'));
        } catch (error) {
            globalNote(error.message);
        }
    }

    async function changeGlobal(method, path, body, done, working) {
        const controls = all('.ytGlobal button, .ytGlobal input, .ytGlobalAdd, .ytGlobalAddress');
        controls.forEach(n => { n.disabled = true; });
        globalNote(working || '');
        let changed = false;
        try {
            showGlobals(await api(method, path, body));
            globalNote(done);
            changed = true;
        } catch (error) {
            globalNote(error.message);
            await globals();   // a switch goes back to how things are
        }
        controls.forEach(n => { n.disabled = false; });
        return changed;
    }

    async function addGlobal() {
        const address = $('.ytGlobalAddress');
        if (!address.value.trim()) return;
        // what was typed stays when it is refused, to be put right
        if (await changeGlobal('POST', 'channels', { Address: address.value }, 'Added.', 'Asking YouTube…')) address.value = '';
    }

    $('.ytGlobalAdd').addEventListener('click', addGlobal);
    $('.ytGlobalAddress').addEventListener('keydown', event => {
        if (event.key === 'Enter') {
            event.preventDefault();   // not the settings form's to save
            addGlobal();
        }
    });

    // ── settings ────────────────────────────────────────────────────────

    const dirty = state => {
        dock.classList.toggle('is-dirty', state);
        if (state) dock.classList.add('is-shown');
    };

    function autoNote() {
        $('.ytAutoNote').textContent = Number($('#ytDownloadPreferredHeight').value) > Number($('#ytDownloadMaxHeight').value)
            ? 'The preferred resolution is above the max allowed one: downloads stop at the max.'
            : '';
    }

    function qualityNote() {
        const wanted = Number($('#ytMinQuality').value);
        const high = $('#ytCodecVp9').checked || $('#ytCodecAv1').checked;
        $('.ytQualityNote').textContent = wanted > 1080 && !high
            ? 'YouTube has H.264 only up to 1080p: larger videos will be downloaded in VP9 or AV1, and players here will transcode them. Tick VP9 or AV1 if your players can show them.'
            : '';
    }

    // the download formats are rows in the preferred order; the setting names them in that order
    const codecRows = () => all('.ytCodecOrder [data-codec]');

    function showCodecOrder() {
        const wanted = $('#ytDownloadCodecOrder').value.toLowerCase().split(',').map(name => name.trim());
        const place = row => wanted.includes(row.dataset.codec) ? wanted.indexOf(row.dataset.codec) : wanted.length;
        // those it does not name follow in the usual order
        const usual = ['h264', 'vp9', 'av1'];
        const rows = codecRows().sort((a, b) => place(a) - place(b) || usual.indexOf(a.dataset.codec) - usual.indexOf(b.dataset.codec));
        for (const row of rows) $('.ytCodecOrder').appendChild(row);
        arrows();
    }

    function arrows() {
        const rows = codecRows();
        rows.forEach((row, at) => {
            row.querySelector('.ytUp').disabled = at === 0;
            row.querySelector('.ytDown').disabled = at === rows.length - 1;
        });
    }

    function move(row, up) {
        const other = up ? row.previousElementSibling : row.nextElementSibling;
        if (!other) return;
        if (up) other.before(row);
        else other.after(row);
        const field = $('#ytDownloadCodecOrder');
        field.value = codecRows().map(each => each.dataset.codec).join(',');
        arrows();
        // as when something is typed: there is something to save
        field.dispatchEvent(new Event('input', { bubbles: true }));
        const pressed = row.querySelector(up ? '.ytUp' : '.ytDown');
        (pressed.disabled ? row.querySelector(up ? '.ytDown' : '.ytUp') : pressed).focus();
    }

    for (const row of codecRows()) {
        row.querySelector('.ytUp').addEventListener('click', () => move(row, true));
        row.querySelector('.ytDown').addEventListener('click', () => move(row, false));
    }

    // a format that plays without transcoding is taken before one that does not, wherever it stands in the order
    function orderNote() {
        const names = { h264: 'H.264', vp9: 'VP9', av1: 'AV1' };
        const ticked = { h264: $('#ytCodecH264').checked, vp9: $('#ytCodecVp9').checked, av1: $('#ytCodecAv1').checked };
        const plays = codec => ticked[codec] || (codec === 'h264' && !Object.values(ticked).some(Boolean));
        const order = codecRows().filter(row => row.querySelector('input').checked).map(row => row.dataset.codec);
        const last = order.reduce((found, codec, at) => plays(codec) ? at : found, -1);
        const passed = order.slice(0, Math.max(last, 0)).filter(codec => !plays(codec)).map(codec => names[codec]);
        const before = order.filter(plays).map(codec => names[codec]);
        $('.ytOrderNote').textContent = passed.length
            ? `${passed.join(' and ')} ${passed.length > 1 ? 'are' : 'is'} not ticked under “Plays without transcoding” (Playback tab), so ${before.join(' and ')} ${before.length > 1 ? 'are' : 'is'} taken first where YouTube has the wanted quality in it.`
            : '';
    }

    async function settings() {
        const config = await ApiClient.getPluginConfiguration(ID);
        for (const field of all('[data-setting]')) {
            const value = config[field.dataset.setting];
            if (field.type === 'checkbox') {
                field.checked = value === true;
            } else {
                // a value set some other way is offered too, so that saving does not change it
                if (field.tagName === 'SELECT' && ![...field.options].some(o => o.value === String(value))) {
                    element('option', field, quality(value)).value = String(value);
                }
                field.value = value ?? '';
            }
        }
        showCodecOrder();
        orderNote();
        qualityNote();
        autoNote();
        pathNote();
        liveNote();
        dirty(false);
        if (tab === 'users') users();   // who is let in shows for the setting just read
    }

    view.querySelector('.youTubeForm').addEventListener('input', event => {
        if (event.target.dataset.setting) {
            dirty(true);
            orderNote();
            qualityNote();
            autoNote();
            pathNote();
            liveNote();
        }
    });

    /** Without "Live now" nothing is checked for live streams, so how often is not asked. */
    function liveNote() {
        $('#ytLive').disabled = !$('#ytLiveNow').checked;
    }

    // ── the download folder ─────────────────────────────────────────────

    const pathField = $('#ytDownloadPath');

    /** Says the folder is needed, while downloading is allowed. */
    function pathNote() {
        const needed = $('#ytAllowDownloads').checked;
        $('.ytPathRequired').textContent = needed ? '(required)' : '';
        pathField.required = needed;
        if (pathField.value.trim() || !needed) $('.ytPathProblem').textContent = '';
    }

    /** Why a folder cannot be used for downloads (null: it can). Jellyfin's own check, which writes a file to it and removes it. */
    async function pathProblem(path) {
        try {
            await ApiClient.ajax({
                type: 'POST', url: ApiClient.getUrl('Environment/ValidatePath'), contentType: 'application/json',
                data: JSON.stringify({ Path: path, ValidateWritable: true }),
            });
            return null;
        } catch (response) {
            return response?.status === 404 ? 'That folder does not exist on the server.' : 'The server cannot write to that folder.';
        }
    }

    const folders = $('.ytBrowser');
    let here = '';

    const listFolders = async path => ApiClient.getJSON(ApiClient.getUrl('Environment/DirectoryContents', { path, includeDirectories: true, includeFiles: false }));

    /** Shows the folders inside one folder ('' lists where the server's folders begin: the drives, or the root). */
    async function openFolder(path) {
        const list = $('.ytBrowserList');
        const note = $('.ytBrowserNote');
        note.textContent = '';
        let entries;
        try {
            entries = path ? await listFolders(path) : await ApiClient.getJSON(ApiClient.getUrl('Environment/Drives'));
        } catch {
            note.textContent = 'That folder cannot be read.';
            return;
        }
        here = path;
        $('.ytBrowserHere').textContent = path || 'The server';
        $('.ytBrowserChoose').disabled = !path;
        list.textContent = '';
        if (path) {
            const parent = await ApiClient.getJSON(ApiClient.getUrl('Environment/ParentPath', { path })).catch(() => null);
            const up = element('button', list);
            up.type = 'button';
            icon(up, 'arrow_upward');
            up.appendChild(document.createTextNode('Up'));
            up.addEventListener('click', () => openFolder(parent || ''));
        }
        // folders whose name begins with a dot are the system's or the plugin's own working places
        const shown = entries.filter(e => (e.Type === 'Directory' || !path) && !(e.Name || '').startsWith('.'));
        for (const entry of shown) {
            const row = element('button', list);
            row.type = 'button';
            icon(row, 'folder');
            row.appendChild(document.createTextNode(entry.Name || entry.Path));
            row.addEventListener('click', () => openFolder(entry.Path));
        }

        if (!shown.length) element('div', list, 'No folders in here.', 'yt-empty');
        list.scrollTop = 0;
    }

    function closeFolders() {
        folders.classList.remove('is-open');
        pathField.focus();
    }

    /** The folder typed, or the nearest one above it that exists. */
    async function startFolder(path) {
        for (let at = path; at;) {
            try {
                await listFolders(at);
                return at;
            } catch {
                at = await ApiClient.getJSON(ApiClient.getUrl('Environment/ParentPath', { path: at })).catch(() => null);
            }
        }

        return '';
    }

    $('.ytBrowse').addEventListener('click', async () => {
        folders.classList.add('is-open');
        await openFolder(await startFolder(pathField.value.trim() || '/'));
    });
    $('.ytBrowserClose').addEventListener('click', closeFolders);
    folders.addEventListener('click', event => {
        if (event.target === folders) closeFolders();
    });
    folders.addEventListener('keydown', event => {
        if (event.key === 'Escape') {
            event.stopPropagation();
            closeFolders();
        }
    });
    $('.ytBrowserChoose').addEventListener('click', async () => {
        const problem = await pathProblem(here);
        if (problem) {
            $('.ytBrowserNote').textContent = problem;
            return;
        }
        pathField.value = here;
        pathField.dispatchEvent(new Event('input', { bubbles: true }));
        closeFolders();
    });

    $('.youTubeForm').addEventListener('submit', async event => {
        event.preventDefault();
        const path = pathField.value.trim();
        if ($('#ytAllowDownloads').checked) {
            // needed while downloading is allowed, and a folder the server can write to
            const problem = path ? await pathProblem(path) : 'Choose the folder to keep downloaded videos in, or switch downloading off.';
            if (problem) {
                $('.ytPathProblem').textContent = problem;
                show('downloads');
                pathField.focus();
                return;
            }
        }

        $('.ytPathProblem').textContent = '';
        const wantedName = $('#ytCollectionName').value.trim();
        const taken = takenNames.find(name => name.toLowerCase() === wantedName.toLowerCase());
        $('.ytNameProblem').textContent = taken ? 'Another collection is already called ' + taken + ': choose another name.' : '';
        if (taken) {
            show('overview');
            $('#ytCollectionName').focus();
            return;
        }
        Dashboard.showLoadingMsg();
        const config = await ApiClient.getPluginConfiguration(ID);
        for (const field of all('[data-setting]')) {
            const key = field.dataset.setting;
            if (field.type === 'checkbox') {
                config[key] = field.checked;
            } else if (field.type === 'number' || field.hasAttribute('data-number')) {
                const value = Number(field.value);
                if (field.value !== '' && Number.isFinite(value)) config[key] = value;
            } else {
                config[key] = field.value.trim();
            }
        }
        Dashboard.processPluginConfigurationUpdateResult(await ApiClient.updatePluginConfiguration(ID, config));
        dirty(false);
        show(tab);
    });

    // ── downloads ───────────────────────────────────────────────────────

    function showDownloads(state) {
        const box = $('.ytDownloads');
        box.textContent = '';
        if (!state.running.length && !state.videos.length) {
            element('div', box, 'Nothing has been downloaded.', 'yt-empty');
            return;
        }
        const rows = table(box, ['Video', 'Quality', 'Size', 'Last watched', '']);
        const remove = (row, video, label) => button(element('td', row, null, 'is-end'), label, 'delete', async event => {
            event.currentTarget.disabled = true;
            try {
                showDownloads(await api('DELETE', 'downloads/' + encodeURIComponent(video)));
            } catch (error) {
                Dashboard.alert(error.message);
            }
        }, 'is-danger');
        for (const job of state.running) {
            const row = element('tr', rows);
            const name = element('td', row, job.title);
            const bar = element('div', name, null, 'yt-bar');
            element('i', bar).style.width = Math.round((job.fraction || 0) * 100) + '%';
            element('td', row, quality(job.quality));
            element('td', row, '—');
            element('td', row, job.stage + (job.fraction === null ? '' : ' ' + Math.round(job.fraction * 100) + '%'));
            remove(row, job.videoId, 'Stop');
        }
        for (const video of state.videos) {
            const row = element('tr', rows);
            element('td', row, video.title || video.videoId);
            element('td', row, quality(video.quality) + (video.codec ? ' · ' + video.codec.split('.')[0] : ''));
            element('td', row, size(video.size));
            element('td', row, new Date(video.usedAt).toLocaleString());
            remove(row, video.videoId, 'Delete');
        }
    }

    async function downloads() {
        clearTimeout(timer);
        try {
            const state = await api('GET', 'downloads');
            if (tab !== 'downloads') return;
            showDownloads(state);
            timer = setTimeout(downloads, state.running.length ? 2000 : 10000);
        } catch (error) {
            $('.ytDownloads').textContent = error.message;
        }
    }

    // ── videos ──────────────────────────────────────────────────────────

    const videoFilters = [['search', '.ytVideoSearch'], ['user', '.ytVideoUser'], ['download', '.ytVideoDownload'], ['check', '.ytVideoCheck']];
    let videoPage = 1;
    let videoAsked = 0;   // only the answer to the latest question is shown
    let typing = null;

    const length = seconds => {
        const whole = Math.round(seconds);
        const two = n => String(n).padStart(2, '0');
        const hours = Math.floor(whole / 3600);
        return (hours ? hours + ':' + two(Math.floor(whole / 60) % 60) : String(Math.floor(whole / 60))) + ':' + two(whole % 60);
    };

    const day = when => new Date(when).toLocaleDateString();

    /** Starts or stops something for one video, then shows the list as it is afterwards. */
    async function videoAction(control, method, path) {
        control.disabled = true;
        $('.ytVideoNote').textContent = '';
        try {
            await api(method, path);
        } catch (error) {
            $('.ytVideoNote').textContent = error.message;
        }
        videos();
    }

    // what a video can be downloaded as: every quality the download settings let, also those the button on a video's
    // page leaves out
    const picker = $('.ytPick');
    let picking = null;   // the list open now

    const FORMATS = { h264: 'H.264', vp9: 'VP9', av1: 'AV1' };
    const described = option => [
        quality(option.quality), FORMATS[option.codec] || option.codec, option.fps ? option.fps + ' fps' : '', option.hdr ? 'HDR' : '',
        option.size ? 'about ' + size(option.size) : '',
    ].filter(Boolean).join(' · ');

    function closePicker() {
        picking = null;
        picker.classList.remove('is-open');
    }

    async function pickDownload(video) {
        const asked = picking = {};
        const path = 'videos/' + encodeURIComponent(video.videoId) + '/download';
        const list = $('.ytPickList');
        const note = $('.ytPickNote');
        $('.ytPickVideo').textContent = video.title;
        list.textContent = '';
        note.textContent = 'Looking up what there is…';
        picker.classList.add('is-open');
        const choice = (title, detail, query, kind) => {
            const node = element('button', list, null, kind);
            node.type = 'button';
            element('span', node, title);
            element('small', node, detail);
            node.addEventListener('click', () => {
                closePicker();
                videoAction(node, 'POST', path + query);
            });
            return node;
        };
        // offered at once: it needs no list
        const automatic = choice('Automatic', 'The quality and format the settings ask for', '', 'ytPickAutomatic');
        automatic.focus();
        let answer;
        try {
            answer = await api('GET', path + '/options');
        } catch (error) {
            if (picking === asked) note.textContent = error.message;
            return;
        }
        if (picking !== asked) return;   // closed meanwhile
        automatic.lastChild.textContent = answer.automatic ? 'Takes ' + described(answer.automatic) : 'Nothing fits the download settings';
        automatic.disabled = !answer.automatic;
        for (const option of answer.options) {
            const node = choice(described(option), option.transcodes ? 'Some players need it transcoded' : '',
                '?quality=' + option.quality + '&codec=' + encodeURIComponent(option.codec) + '&highFps=' + option.highFps, 'ytPickOption');
            node.dataset.quality = option.quality;
            node.dataset.codec = option.codec;
        }
        const hidden = answer.hidden ? answer.hidden + ' more not allowed by the download settings.' : '';
        note.textContent = answer.options.length ? hidden : ('Nothing can be picked. ' + hidden).trim();
    }

    $('.ytPickClose').addEventListener('click', closePicker);
    picker.addEventListener('click', event => {
        if (event.target === picker) closePicker();
    });
    picker.addEventListener('keydown', event => {
        if (event.key === 'Escape') {
            event.stopPropagation();
            closePicker();
        }
    });

    function videoCell(row, video) {
        const box = element('div', element('td', row), null, 'yt-video');
        if (/^https:\/\//.test(video.thumbnail || '')) {
            const image = element('img', box);
            image.src = video.thumbnail;
            image.alt = '';
            image.loading = 'lazy';
            image.referrerPolicy = 'no-referrer';
        } else {
            element('span', box, null, 'yt-thumb');
        }
        const label = element('div', box, null, 'yt-label');
        element('b', label, video.title);
        element('span', label, [video.creator, video.live ? 'Live now' : video.duration ? length(video.duration) : null,
            video.published ? day(video.published) : null].filter(Boolean).join(' · '));
    }

    function accessCell(row, video) {
        const box = element('div', element('td', row), null, 'yt-badges');
        for (const user of video.users) {
            const note = !user.access ? ' (no access)' : user.follows ? '' : user.searched ? ' (search)' : ' (history)';
            const badge = element('span', box, user.username + note, 'yt-badge ' + (user.access ? 'is-own' : 'is-off'));
            badge.title = !user.access ? 'This account is disabled, or may not open the YouTube channel'
                : [user.follows ? 'Follows the creator' : '', user.searched ? 'Found it by searching' : '',
                    user.follows || user.searched ? '' : 'Watched or downloaded it'].filter(Boolean).join('; ');
        }
    }

    function checkCell(row, check) {
        const cell = element('td', row, null, 'yt-state ytCheckState');
        const [label, kind] = {
            yes: ['Checked', 'is-on'], waiting: ['Waiting', ''], retrying: ['Will retry', 'is-rest'], failed: ['Failed', 'is-off'],
            live: ['Live', ''], no: ['Not checked', ''],
        }[check.state];
        element('span', cell, label, 'yt-badge ' + kind);
        element('small', cell, check.words + (check.at ? ' (' + clock(check.at) + ')' : ''));
    }

    function downloadCell(row, video, allowed) {
        const download = video.download;
        const cell = element('td', row, null, 'yt-state ytDownloadState');
        const remove = (label, question) => button(cell, label, 'delete', event => {
            if (!question || window.confirm(question)) videoAction(event.currentTarget, 'DELETE', 'downloads/' + encodeURIComponent(video.videoId));
        }, 'is-danger ytVideoRemove');
        const fetch = label => {
            const control = button(cell, label, 'download', () => pickDownload(video), 'is-primary ytVideoFetch');
            control.disabled = !video.canDownload;
            if (!allowed) control.title = 'Downloading is switched off on the Downloads tab';
        };
        if (download.state === 'running') {
            const percent = download.fraction === null ? '' : ' ' + Math.round(download.fraction * 100) + '%';
            element('span', cell, 'Downloading' + percent, 'yt-badge is-own');
            element('i', element('div', cell, null, 'yt-bar')).style.width = Math.round((download.fraction || 0) * 100) + '%';
            element('small', cell, quality(download.quality) + ' · ' + download.stage);
            remove('Stop');
        } else if (download.state === 'yes') {
            element('span', cell, 'Downloaded', 'yt-badge is-on');
            const watched = Math.max(...download.files.map(f => Date.parse(f.usedAt)));
            element('small', cell, download.files.map(f => quality(f.quality)).join(', ') + ' · ' + size(download.size) + ' · last used ' + clock(watched));
            remove('Delete', 'Delete the download of “' + video.title + '”?');
        } else if (download.state === 'failed') {
            element('span', cell, 'Failed', 'yt-badge is-off');
            element('small', cell, download.error);
            fetch('Try again');
        } else if (video.live) {
            element('span', cell, 'Not for live streams', 'yt-badge');
        } else {
            element('span', cell, 'Not downloaded', 'yt-badge');
            element('br', cell);
            fetch('Download');
        }
    }

    function showVideos(state) {
        videoPage = state.page;
        $('.ytVideoCounts').textContent = state.total + ' video(s) · ' + state.checked + ' checked · ' + state.downloaded + ' downloaded'
            + (state.downloading ? ' · ' + state.downloading + ' downloading' : '');
        const user = $('.ytVideoUser');
        const chosen = user.value;
        const wanted = [['', 'All users'], ...state.users.map(u => [u.id, u.name])];
        if (JSON.stringify([...user.options].map(o => [o.value, o.textContent])) !== JSON.stringify(wanted)) {
            user.textContent = '';
            for (const [value, name] of wanted) element('option', user, name).value = value;
            user.value = wanted.some(([value]) => value === chosen) ? chosen : '';
        }
        $('.ytVideoPage').textContent = 'Page ' + state.page + ' of ' + state.pages + ' (' + state.found + ' video(s))';
        $('.ytVideoBack').disabled = state.page <= 1;
        $('.ytVideoNext').disabled = state.page >= state.pages;
        const box = $('.ytVideoList');
        box.textContent = '';
        if (!state.videos.length) {
            element('div', box, state.total ? 'No video matches.' : 'No videos yet: they appear when users follow creators or search.', 'yt-empty');
            return;
        }
        const rows = table(box, ['Video', 'Users with access', 'Media info', 'Download']);
        for (const video of state.videos) {
            const row = element('tr', rows);
            row.dataset.video = video.videoId;
            videoCell(row, video);
            accessCell(row, video);
            checkCell(row, video.check);
            downloadCell(row, video, state.downloadsAllowed);
        }
    }

    async function videos() {
        clearTimeout(timer);
        const asked = ++videoAsked;
        const query = new URLSearchParams({ page: String(videoPage) });
        for (const [name, selector] of videoFilters) {
            const value = $(selector).value.trim();
            if (value) query.set(name, value);
        }
        let wait = 15000;
        try {
            const state = await api('GET', 'videos?' + query);
            if (tab !== 'videos' || asked !== videoAsked) return;
            showVideos(state);
            if (state.downloading) wait = 2000;
        } catch (error) {
            if (tab !== 'videos' || asked !== videoAsked) return;
            $('.ytVideoList').textContent = error.message;
        }
        clearTimeout(timer);
        timer = setTimeout(videos, wait);
    }

    const refilter = () => {
        videoPage = 1;
        videos();
    };
    $('.ytVideoSearch').addEventListener('input', () => {
        clearTimeout(typing);
        typing = setTimeout(refilter, 300);
    });
    // the filters sit inside the settings form: Enter must not save the settings
    $('.ytVideoSearch').addEventListener('keydown', event => {
        if (event.key === 'Enter') {
            event.preventDefault();
            clearTimeout(typing);
            refilter();
        }
    });
    for (const selector of ['.ytVideoUser', '.ytVideoDownload', '.ytVideoCheck']) $(selector).addEventListener('change', refilter);
    $('.ytVideoBack').addEventListener('click', () => { videoPage -= 1; videos(); });
    $('.ytVideoNext').addEventListener('click', () => { videoPage += 1; videos(); });

    // ── users ───────────────────────────────────────────────────────────

    async function users() {
        const box = $('.ytUsers');
        let list;
        try {
            list = await api('GET', 'users');
        } catch (error) {
            box.textContent = error.message;
            return;
        }
        box.textContent = '';
        const selected = $('#ytUserAccess').value === 'Selected';
        const rows = table(box, ['User', 'Access', 'Creators', 'Search', 'Playback', '']);
        for (const user of list) {
            const row = element('tr', rows);
            row.dataset.user = user.name;
            const name = element('div', element('td', row), null, 'yt-user');
            element('span', name, user.name.slice(0, 1), 'yt-avatar');
            element('span', name, user.name);
            if (user.damaged) element('span', name, 'Damaged file', 'yt-badge is-off ytUserDamaged');
            const access = element('td', row);
            if (selected) {
                const toggle = element('label', access, null, 'yt-switch');
                const granted = element('input', toggle, null, 'ytUserAccessToggle');
                granted.type = 'checkbox';
                granted.checked = user.accessGranted;
                granted.setAttribute('aria-label', user.name + ' may use YouTube');
                element('i', toggle);
                granted.addEventListener('change', () => grant(user, granted));
            } else {
                element('span', access, 'All users', 'yt-badge is-on');
            }
            element('td', row, String(user.creators));
            const search = element('td', row);
            element('span', search, user.searchBlocked ? 'Blocked' : 'Allowed', 'yt-badge ' + (user.searchBlocked ? 'is-off' : 'is-on'));
            if (user.searchResults) element('span', search, ' ' + user.searchResults + ' result(s)');
            const own = [];
            if (user.minQuality !== null) own.push('at least ' + quality(user.minQuality));
            if (user.preferDownload !== null) own.push(user.preferDownload ? 'downloads first' : 'streams first');
            element('span', element('td', row), own.join(', ') || 'Server settings', 'yt-badge' + (own.length ? ' is-own' : ''));
            button(element('td', row, null, 'is-end'), 'Edit', 'edit', () => edit(user.id), 'is-primary ytEdit');
        }
    }

    /** Lets a user in, or keeps them out; it takes effect at once, as the other changes in the table do. */
    async function grant(user, toggle) {
        toggle.disabled = true;
        try {
            await api('PUT', 'users/' + user.id + '/access', { Allowed: toggle.checked });
            user.accessGranted = toggle.checked;
        } catch (error) {
            toggle.checked = !toggle.checked;
            window.alert(error.message);
        }
        toggle.disabled = false;
    }

    // the table shows who is let in only while the server lets in selected users
    $('#ytUserAccess').addEventListener('change', () => { if (tab === 'users') users(); });

    // ── connection: proxies and cookies ─────────────────────────────────

    const blocked = state => all('.ytBlocked').forEach(node => { node.hidden = !state; });

    async function call(method, path, body) {
        return api(method, 'network' + (path ? '/' + path : ''), body);
    }

    async function network() {
        try {
            showNetwork(await call('GET', ''));
        } catch (error) {
            $('.ytNetworkNote').textContent = error.message;
        }
    }

    /** Runs a change from a table row and shows how things stand afterwards. */
    async function act(method, path, body, working) {
        const note = $('.ytNetworkNote');
        const controls = all('[data-panel="network"] button, [data-panel="network"] input').filter(n => !n.disabled);
        controls.forEach(n => { n.disabled = true; });
        note.textContent = working || '';
        try {
            const state = await call(method, path, body);
            showNetwork(state);
            note.textContent = state.test ? state.test.message : '';
        } catch (error) {
            note.textContent = error.message;
        }
        controls.forEach(n => { n.disabled = false; });
    }

    const clock = when => new Date(when).toLocaleString();

    function standing(cell, entry) {
        const badges = {
            off: ['Off', ''], failed: ['Failed', 'is-off'], resting: ['Resting', 'is-rest'], ok: ['Working', 'is-on'], untried: ['Not tried yet', ''],
        };
        const [label, kind] = badges[entry.state];
        element('span', cell, label, 'yt-badge ' + kind);
        if (entry.state === 'resting') element('small', cell, entry.problem + ': tried after the others until ' + clock(entry.restingUntil));
        else if (entry.problem) element('small', cell, entry.problem + (entry.problemAt ? ' (' + clock(entry.problemAt) + ')' : ''));
        else if (entry.state === 'ok') element('small', cell, 'Last worked ' + clock(entry.workedAt));
    }

    /** The parts every row of both lists has: its place, the switch and the buttons. */
    function entries(box, kind, list, damagedList, headings, middle, edit) {
        box.textContent = '';
        for (const file of damagedList) {
            const line = element('div', box, null, 'yt-row ytBrokenEntry');
            line.style.padding = '.75em 1.1em';
            const label = element('div', line, null, 'yt-label');
            element('b', label, file.file);
            element('span', label, 'This file cannot be used: ' + file.problem + '.');
            element('span', line, 'Broken', 'yt-badge is-off');
            if (file.copyFrom) button(line, 'Restore', 'restore', () => restoreDamaged(file), 'is-primary ytBrokenRestore');
            button(line, 'Delete', 'delete', () => removeDamaged(file.file), 'is-danger ytBrokenDelete');
        }
        if (!list.length && damagedList.length) return;
        if (!list.length) {
            element('div', box, kind === 'proxies' ? 'No proxies: the server connects to YouTube directly.' : 'No cookies: YouTube is asked without signing in.', 'yt-empty');
            return;
        }
        const rows = table(box, ['#', 'Name', ...headings, 'Status', 'On', '']);
        list.forEach((entry, at) => {
            const row = element('tr', rows);
            row.dataset.name = entry.name;
            element('td', row, String(at + 1));
            element('td', row, entry.name);
            middle(row, entry);
            standing(element('td', row), entry);
            const toggle = element('label', element('td', row), null, 'yt-switch');
            const on = element('input', toggle, null, 'ytOn');
            on.type = 'checkbox';
            on.checked = entry.enabled;
            on.setAttribute('aria-label', 'Use ' + entry.name);
            element('i', toggle);
            on.addEventListener('change', () => act('PUT', kind + '/' + entry.id, { Enabled: on.checked }));
            const actions = element('div', element('td', row), null, 'yt-actions');
            const move = (by, name, label, className) => {
                const control = button(actions, '', name, () => {
                    const ids = list.map(e => e.id);
                    [ids[at], ids[at + by]] = [ids[at + by], ids[at]];
                    act('PUT', kind + '/order', { Ids: ids });
                }, className);
                control.setAttribute('aria-label', label + ' ' + entry.name);
                control.title = label;
                control.disabled = at + by < 0 || at + by >= list.length;
            };
            move(-1, 'arrow_upward', 'Move up', 'ytUp');
            move(1, 'arrow_downward', 'Move down', 'ytDown');
            button(actions, 'Test', 'network_check', () => act('POST', kind + '/' + entry.id + '/test', undefined, 'Testing ' + entry.name + '…'), 'ytTest');
            button(actions, 'Edit', 'edit', () => edit(entry), 'ytChange');
            button(actions, 'Delete', 'delete', () => {
                if (window.confirm('Delete ' + entry.name + '?')) act('DELETE', kind + '/' + entry.id);
            }, 'is-danger ytDelete');
        });
    }

    let schemes = [];

    function showNetwork(state) {
        if (tab !== 'network') return;
        schemes = state.schemes;
        blocked(state.blocked);
        entries($('.ytProxies'), 'proxies', state.proxies, state.brokenProxies, ['Address'], (row, proxy) => {
            const cell = element('td', row, proxy.scheme + '://' + proxy.host + ':' + proxy.port);
            if (proxy.username) element('small', cell, 'as ' + proxy.username + (proxy.hasPassword ? ', with a password' : ''));
        }, proxyForm);
        entries($('.ytCookies'), 'cookies', state.cookies, state.brokenCookies, ['Account'], (row, set) => {
            const cell = element('td', row);
            element('span', cell, set.signedIn ? 'Signed in' : 'Not signed in', 'yt-badge ' + (set.signedIn ? 'is-on' : 'is-off'));
            element('small', cell, set.count + ' cookies, added or replaced ' + clock(set.changedAt)
                + (set.expires ? '; sign-in good until ' + new Date(set.expires).toLocaleDateString() : ''));
        }, cookieForm);
    }

    /** A form in the dialog; <c>save</c> sends it and answers with how the connection stands. */
    function form(title, build, save) {
        editing = 'form';
        $('#ytEditorTitle').textContent = title;
        const note = $('.ytEditorNote');
        note.textContent = '';
        const body = $('.ytEditorBody');
        body.textContent = '';
        body.style.cssText = '';
        const values = build(body);
        const actions = element('div', body, null, 'yt-add');
        const submit = async () => {
            control.disabled = true;
            note.textContent = 'Saving…';
            try {
                const state = await save(values());
                editor.classList.remove('is-open');
                editing = null;
                body.onkeydown = null;
                body.textContent = '';   // nothing typed stays behind
                showNetwork(state);
                $('.ytNetworkNote').textContent = 'Saved.';
            } catch (error) {
                note.textContent = error.message;
                control.disabled = false;
            }
        };
        const control = button(actions, 'Save', 'save', submit, 'is-primary ytFormSave');
        // Enter in a field saves; the dialog is not part of the settings form
        body.onkeydown = event => {
            if (event.key === 'Enter' && event.target.tagName === 'INPUT') {
                event.preventDefault();
                submit();
            }
        };
        editor.classList.add('is-open');
    }

    function stacked(parent, title, control, description) {
        const node = element('label', parent, null, 'yt-stack');
        element('b', node, title);
        node.appendChild(control);
        if (description) element('span', node, description);
        return control;
    }

    function input(type, className, value) {
        const node = document.createElement(type === 'textarea' ? 'textarea' : 'input');
        if (type !== 'textarea') node.type = type;
        node.className = className;
        node.value = value ?? '';
        node.autocomplete = 'off';
        node.spellcheck = false;
        return node;
    }

    function proxyForm(proxy) {
        form(proxy ? 'Edit ' + proxy.name : 'Add a proxy', body => {
            const name = stacked(body, 'Name', input('text', 'ytName', proxy?.name), 'Optional.');
            const type = document.createElement('select');
            type.className = 'ytScheme';
            const labels = {
                http: 'HTTP', https: 'HTTPS (encrypted to the proxy)', socks4: 'SOCKS4', socks4a: 'SOCKS4a (names looked up by the proxy)',
                socks5: 'SOCKS5', socks5h: 'SOCKS5h (names looked up by the proxy)',
            };
            for (const scheme of schemes) element('option', type, labels[scheme] || scheme).value = scheme;
            type.value = proxy?.scheme || 'http';
            stacked(body, 'Type', type);
            const host = stacked(body, 'Host', input('text', 'ytHost', proxy?.host), 'A name or address. A whole address (socks5://user:password@host:1080) may be pasted here.');
            const port = stacked(body, 'Port', input('number', 'ytPort', proxy?.port));
            const user = stacked(body, 'User name', input('text', 'ytUser', proxy?.username), 'Leave empty if the proxy asks for none.');
            const password = stacked(body, 'Password', input('password', 'ytPassword'),
                proxy?.hasPassword ? 'Leave empty to keep the stored password; clear the user name to remove both.' : 'SOCKS4 takes no password.');
            password.autocomplete = 'new-password';
            return () => ({
                Name: name.value, Scheme: type.value, Host: host.value, Port: port.value === '' ? null : Number(port.value),
                Username: user.value, Password: password.value === '' ? null : password.value,
            });
        }, values => call(proxy ? 'PUT' : 'POST', proxy ? 'proxies/' + proxy.id : 'proxies', values));
    }

    function cookieForm(set) {
        form(set ? 'Edit ' + set.name : 'Add cookies', body => {
            element('p', body, 'These cookies sign in as their Google account for everyone using this server, and give whoever holds them '
                + 'access to it: use an account made for this. Export them from a private browser window signed in to YouTube, then '
                + 'close that window, or YouTube may replace them soon. Stored cookies are never shown again.');
            const name = stacked(body, 'Name', input('text', 'ytName', set?.name), 'For you, to tell the accounts apart.');
            const file = document.createElement('input');
            file.type = 'file';
            file.accept = '.txt,.json,text/plain,application/json';
            file.className = 'ytCookieFile';
            stacked(body, 'From a file', file);
            const text = stacked(body, set ? 'New cookies' : 'Cookies', input('textarea', 'ytCookieText'),
                (set ? 'Leave empty to keep the stored ones. ' : '') + 'A Netscape cookies.txt, or the JSON of an extension such as Cookie-Editor. Only YouTube\'s and Google\'s are kept.');
            file.addEventListener('change', async () => {
                const chosen = file.files[0];
                if (!chosen) return;
                if (chosen.size > 1000000) {
                    $('.ytEditorNote').textContent = 'That file is too large to be a cookies file.';
                    return;
                }
                text.value = await chosen.text();
            });
            return () => ({ Name: name.value, Content: text.value });
        }, values => call(set ? 'PUT' : 'POST', set ? 'cookies/' + set.id : 'cookies', values));
    }

    // ── one user ────────────────────────────────────────────────────────

    function closeEditor() {
        editor.classList.remove('is-open');
        const was = editing;
        editing = null;
        const body = $('.ytEditorBody');
        body.onkeydown = null;
        body.textContent = '';   // nothing typed stays behind
        if (was !== 'form') users();
        else network();
    }

    async function edit(id) {
        editing = id;
        $('#ytEditorTitle').textContent = '';
        $('.ytEditorNote').textContent = '';
        $('.ytEditorBody').textContent = 'Loading…';
        editor.classList.add('is-open');
        try {
            const user = await api('GET', 'users/' + id);
            if (editing === id) showUser(user);
        } catch (error) {
            $('.ytEditorNote').textContent = error.message;
        }
    }

    /** Makes one change to the user being edited and shows how they stand afterwards. */
    async function change(method, path, body, done) {
        const id = editing;
        const note = $('.ytEditorNote');
        const controls = all('.ytEditorBody button, .ytEditorBody input, .ytEditorBody select').filter(n => !n.disabled);
        controls.forEach(n => { n.disabled = true; });
        note.textContent = 'Working…';
        try {
            const user = await api(method, 'users/' + id + '/' + path, body);
            if (editing !== id) return;
            showUser(user);
            note.textContent = done;
        } catch (error) {
            note.textContent = error.message;
            controls.forEach(n => { n.disabled = false; });
        }
    }

    function card(parent, title, iconName, className) {
        const node = element('div', parent, null, 'yt-card ' + className);
        const head = element('h3', node);
        icon(head, iconName);
        head.appendChild(document.createTextNode(title));
        return element('div', node, null, 'yt-body');
    }

    function row(parent, title, description) {
        const node = element('div', parent, null, 'yt-row');
        const label = element('div', node, null, 'yt-label');
        element('b', label, title);
        if (description) element('span', label, description);
        return node;
    }

    function choice(parent, options, value) {
        const select = element('select', parent);
        for (const [optionValue, label] of options) element('option', select, label).value = optionValue;
        select.value = value;
        return select;
    }

    function showUser(user) {
        $('#ytEditorTitle').textContent = user.name;
        const body = $('.ytEditorBody');
        body.textContent = '';
        body.style.cssText = 'display:grid;gap:1em;';

        // playback and whether they may search are saved together
        const preferences = card(body, 'Playback, downloads and search', 'tune', 'ytUserSettings');
        const minimum = choice(row(preferences, 'Preferred minimum quality'),
            [['', 'Server setting'], ...[360, 480, 720, 1080, 1440, 2160, 4320].map(q => [String(q), quality(q)])],
            user.minQuality === null ? '' : String(user.minQuality));
        minimum.className = 'ytUserQuality';
        const prefer = choice(row(preferences, 'Download or stream'),
            [['', 'Server setting'], ['true', 'Download before playing'], ['false', 'Stream when possible']],
            user.preferDownload === null ? '' : String(user.preferDownload));
        prefer.className = 'ytUserPrefer';
        const choose = choice(row(preferences, 'Download button', 'Whether the download button on a video\'s page lists the qualities to pick from, or always downloads in the automatic quality.'),
            [['false', 'Automatic quality'], ['true', 'Choose quality']], String(user.chooseQuality === true));
        choose.className = 'ytUserChoose';
        const searchRow = row(preferences, 'May search YouTube', 'Also needs search to be switched on for the server.');
        const toggle = element('label', searchRow, null, 'yt-switch');
        const allowed = element('input', toggle, null, 'ytUserSearch');
        allowed.type = 'checkbox';
        allowed.checked = !user.searchBlocked;
        allowed.setAttribute('aria-label', 'May search YouTube');
        element('i', toggle);
        const actions = element('div', preferences, null, 'yt-add');
        button(actions, 'Save', 'save', () => change('PUT', 'settings', {
            SearchBlocked: !allowed.checked,
            MinQuality: minimum.value === '' ? null : Number(minimum.value),
            PreferDownload: prefer.value === '' ? null : prefer.value === 'true',
            ChooseQuality: choose.value === 'true',
        }, 'Saved.'), 'is-primary ytUserSave');
        const clear = button(actions, 'Clear search results (' + user.searchResults + ')', 'delete_sweep',
            () => change('DELETE', 'search', undefined, 'Their search results are cleared.'), 'ytUserClear');
        clear.disabled = !user.searchResults;

        const creators = card(body, 'Followed creators (' + user.creators + ' of ' + user.limit + ')', 'subscriptions', 'ytUserCreators');
        if (!user.following.length) element('div', creators, 'Follows nobody.', 'yt-empty');
        for (const creator of user.following) {
            const line = element('div', creators, null, 'yt-creator');
            if (/^https:\/\//.test(creator.thumbnail || '')) {
                const image = element('img', line);
                image.src = creator.thumbnail;
                image.alt = '';
                image.referrerPolicy = 'no-referrer';
            }
            const label = element('div', line, null, 'yt-label');
            element('b', label, creator.title);
            element('span', label, creator.status);
            button(line, 'Remove', 'person_remove',
                () => change('DELETE', 'creators/' + encodeURIComponent(creator.channelId), undefined, creator.title + ' removed.'), 'is-danger ytUserRemove');
        }
        const add = element('div', creators, null, 'yt-add');
        const address = element('input', add, null, 'ytUserAddress');
        address.type = 'text';
        address.placeholder = '@name or a YouTube channel address';
        address.setAttribute('aria-label', 'Creator to follow');
        const follow = () => {
            if (address.value.trim()) change('POST', 'creators', { Address: address.value }, 'Added.');
        };
        address.addEventListener('keydown', event => {
            if (event.key === 'Enter') {
                event.preventDefault();
                follow();
            }
        });
        button(add, 'Follow', 'person_add', follow, 'is-primary ytUserFollow');
    }

    $('.ytAddProxy').addEventListener('click', () => proxyForm(null));
    $('.ytAddCookies').addEventListener('click', () => cookieForm(null));
    $('.ytEditorClose').addEventListener('click', closeEditor);
    editor.addEventListener('click', event => {
        if (event.target === editor) closeEditor();
    });
    view.addEventListener('keydown', event => {
        if (event.key === 'Escape' && editing) {
            event.stopPropagation();
            closeEditor();
        }
    });
    for (const node of all('.yt-tab')) node.addEventListener('click', () => show(node.dataset.tab));

    view.addEventListener('viewshow', () => {
        unclip();
        backupLoaded = false;
        Dashboard.showLoadingMsg();
        settings().finally(() => Dashboard.hideLoadingMsg());
        show(tab);
    });
    view.addEventListener('viewbeforehide', () => {
        closePicker();
        reclip();
        clearTimeout(timer);
        clearTimeout(typing);
        editor.classList.remove('is-open');
        folders.classList.remove('is-open');
        editing = null;
    });
}
