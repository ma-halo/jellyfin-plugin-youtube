// Run by the JavaScript Injector plugin for signed-in users. On the pages of the YouTube folder: a box to search YouTube
// (unless the settings switch it off) and "Manage Channels", on "Recent searches" a delete button on each search's card, on a video's page a
// button to follow its channel, and, for a user who follows nobody, where to follow creators. The server decides what is
// shown; text is only ever set as text.
(() => {
    'use strict';
    if (window.youTubePluginHint) return;
    window.youTubePluginHint = true;

    const AGAIN = 10000;   // while on a YouTube page: following a creator takes the hint away
    const plain = id => String(id || '').replace(/-/g, '').toLowerCase();
    const answers = new Map();   // what the server said of a page, by user and the page's folder
    let asking = false;
    let typed = '';   // kept while moving between the folders

    // the folder the shown page lists, and whether it is a list; nothing on most pages
    const place = () => {
        const [path, text] = window.location.hash.split('?');
        const query = new URLSearchParams(text || '');
        const id = plain(query.get('parentId') || query.get('topParentId') || query.get('id'));
        return /^[0-9a-f]{32}$/.test(id) ? { id, list: !/details/.test(path) } : null;
    };

    const address = id => `#/list?parentId=${id}&serverId=${ApiClient.serverId()}`;
    const shownPage = () => [...document.querySelectorAll('.page:not(.hide)')].pop();

    // Jellyfin Web's own navigation, as when something is clicked: nothing is loaded anew
    const go = path => {
        if (window.Emby?.Page?.show) window.Emby.Page.show(path);
        else window.location.hash = path;
    };

    // After a change: the pages Jellyfin Web holds still show what was there. Their grids ask the server again when
    // they are gone back to, and with redraw() the shown one does at once.
    const stale = () => {
        for (const grid of document.querySelectorAll('.page .itemsContainer')) grid.needsRefresh = true;
    };

    function redraw() {
        stale();
        // a folder that has meanwhile gone answers with an error: there is nothing to draw then
        shownPage()?.querySelector('.itemsContainer')?.refreshItems?.()?.catch?.(() => null);
    }

    const call = (type, path, body) => {
        const options = { type, url: ApiClient.getUrl(path), dataType: 'json' };
        if (body !== undefined) Object.assign(options, { data: JSON.stringify(body), contentType: 'application/json' });
        return ApiClient.ajax(options);
    };

    const why = async failed => (await failed?.json?.().catch(() => null))?.detail || 'That did not work: try again.';

    async function ask(key, id) {
        asking = true;
        let answer = null;
        try {
            answer = await call('GET', `YouTube/me/page?id=${id}`);
        } catch {
            // the plugin is switched off, or the server is away: asked again in a while
        }
        answers.set(key, { ...answer, until: !answer || answer.inside || answer.video ? Date.now() + AGAIN : Infinity });
        asking = false;
    }

    function element(tag, parent, text, style) {
        const node = parent.appendChild(document.createElement(tag));
        if (text) node.textContent = text;
        if (style) node.style.cssText = style;
        return node;
    }

    function hint() {
        const node = element('div', document.body, '', 'position:fixed;left:50%;bottom:14vh;transform:translateX(-50%);z-index:1000;width:min(34em,90vw);box-sizing:border-box;padding:1.2em 1.4em;border-radius:.7em;background:rgba(24,24,26,.96);color:#eee;box-shadow:0 .5em 2em rgba(0,0,0,.6);text-align:center;');
        node.className = 'ytHint';
        node.setAttribute('role', 'status');
        element('div', node, 'No channels followed', 'font-weight:600;font-size:1.15em;');
        element('p', node, 'Click your icon in the top right, go to Settings and choose YouTube to follow some.', 'margin:.5em 0 .9em;');
        const link = element('a', node, 'Open Settings', 'display:inline-block;margin:0;padding:.7em 1.4em;text-decoration:none;');
        link.href = '#/mypreferencesmenu';
        link.className = 'raised button-submit emby-button';
    }

    // cards get their buttons on hover; a screen that cannot hover gets a button on the search's own page instead
    const hovers = () => window.matchMedia('(hover: hover)').matches;

    // a dialog in the page, instead of the browser's own prompts. Without "confirm" it only tells something.
    function dialog(title, text, confirm) {
        document.querySelector('.ytDialog')?.remove();
        return new Promise(resolve => {
            const held = document.activeElement;
            const shade = element('div', document.body, '', 'position:fixed;inset:0;z-index:100000;background:rgba(0,0,0,.65);display:flex;align-items:center;justify-content:center;padding:3vw;');
            shade.className = 'ytDialog';
            const box = element('div', shade, '', 'background:#2a2a2a;color:#eee;border-radius:.5em;width:min(28em,100%);box-sizing:border-box;padding:1.4em;box-shadow:0 .5em 2em rgba(0,0,0,.6);');
            box.setAttribute('role', 'alertdialog');
            box.setAttribute('aria-modal', 'true');
            box.setAttribute('aria-label', title);
            element('h3', box, title, 'margin:0 0 .6em;');
            element('p', box, text, 'margin:0 0 1.2em;overflow-wrap:anywhere;');
            const row = element('div', box, '', 'display:flex;flex-wrap:wrap;justify-content:flex-end;gap:.6em;');
            const done = answer => {
                window.removeEventListener('hashchange', away);
                shade.remove();
                held?.focus?.();
                resolve(answer);
            };
            const away = () => done(false);
            const button = (label, answer) => {
                const made = element('button', row, label, 'margin:0;padding:.7em 1.4em;');
                made.type = 'button';
                made.className = 'raised emby-button';
                made.addEventListener('click', () => done(answer));
                return made;
            };
            const dismiss = button(confirm ? 'Cancel' : 'Close', false);
            dismiss.classList.add('ytDialogCancel');
            if (confirm) {
                const yes = button(confirm, true);
                yes.classList.add('ytDialogConfirm');
                yes.style.background = '#a12622';
            }
            shade.addEventListener('click', event => {
                event.stopPropagation();
                if (event.target === shade) done(false);
            });
            // keys stay here: Jellyfin would take them as its shortcuts, Escape as "back"
            shade.addEventListener('keydown', event => {
                event.stopPropagation();
                if (event.key === 'Escape') done(false);
            });
            window.addEventListener('hashchange', away);
            dismiss.focus();
        });
    }

    async function forget(id, term) {
        if (!await dialog('Delete this search?', `“${term}” and its folder will be removed.`, 'Delete')) return null;
        return call('DELETE', `YouTube/me/searches/${id}`);
    }

    // next to "mark played" and "add to favourites" on each search's card
    function cardButtons() {
        const here = place();
        const user = window.ApiClient?.getCurrentUserId?.();
        const searches = here && user ? answers.get(`${user}:${here.id}`)?.searches : null;
        if (!searches) return;
        const terms = new Map(searches.map(s => [s.id, s.term]));
        for (const row of document.querySelectorAll('.page:not(.hide) .card .cardOverlayButton-br')) {
            const card = row.closest('.card');
            const id = plain(card?.dataset.id);
            if (!terms.has(id) || row.querySelector('.ytCardForget')) continue;
            const button = document.createElement('button');
            button.type = 'button';
            button.className = 'ytCardForget cardOverlayButton cardOverlayButton-hover paper-icon-button-light';
            button.title = 'Delete this search';
            button.setAttribute('aria-label', 'Delete this search');
            element('span', button, '', '').className = 'material-icons cardOverlayButtonIcon cardOverlayButtonIcon-hover delete';
            button.firstChild.setAttribute('aria-hidden', 'true');
            button.addEventListener('click', async event => {
                // not the card's own click, which opens the folder
                event.preventDefault();
                event.stopPropagation();
                try {
                    const done = await forget(id, terms.get(id));
                    if (!done) return;
                    if (plain(done.next) === here.id) {
                        redraw();
                    } else {
                        // the last one took "Recent searches" along: there is nothing left to draw, nor to go "back" to
                        stale();
                        window.location.replace(address(done.next));
                    }
                } catch (failed) {
                    dialog('The search was not deleted', await why(failed));
                }
            });
            // before the card's menu ("more")
            row.insertBefore(button, row.querySelector('[data-action="menu"]'));
        }
    }

    // beside the channel's name on a video's page
    function followButton(page, video, id) {
        const tagline = [...page.querySelectorAll('.tagline')].find(n => !n.classList.contains('hide') && n.textContent.trim());
        const node = document.createElement('span');
        node.className = 'ytFollow';
        node.dataset.for = id;
        node.dataset.shows = `${video.following}`;
        node.style.cssText = 'display:inline-flex;align-items:center;gap:.7em;margin-left:.8em;vertical-align:middle;font-style:normal;font-size:.8em;';
        if (tagline) {
            tagline.appendChild(node);
        } else {
            // the name is not there yet: given here, above the description
            const line = document.createElement('div');
            line.className = 'ytFollowLine';
            line.style.cssText = 'margin:.8em 0;font-size:1.2em;';
            element('span', line, video.channel);
            line.appendChild(node);
            const before = page.querySelector('.overview')?.parentElement || page.querySelector('.detailSectionContent');
            if (!before) return;
            before.before(line);
        }

        if (video.following) {
            element('span', node, 'Following', 'opacity:.7;');
            return;
        }

        const button = element('button', node, 'Follow channel', 'margin:0;padding:.45em 1em;');
        button.type = 'button';
        button.className = 'raised button-submit emby-button';
        button.addEventListener('click', async () => {
            button.disabled = true;
            button.textContent = 'Following…';
            try {
                await call('POST', `YouTube/me/items/${id}/follow`);
                video.following = true;
                node.dataset.shows = 'true';
                node.textContent = '';
                element('span', node, 'Following', 'opacity:.7;');
            } catch (failed) {
                button.disabled = false;
                button.textContent = 'Follow channel';
                button.title = await why(failed);
                dialog('The channel was not followed', button.title);
            }
        });
    }

    // the dialog of the user's settings, from the other script of the plugin; absent when that one is not in the page
    const manager = () => window.youTubePlugin?.manage;

    const shows = answer => `${answer.searchBox}|${answer.term || ''}|${!!manager()}`;

    // above the list's own buttons, as part of the page
    function bar(page, answer, id) {
        const node = document.createElement('div');
        node.className = 'ytBar';
        node.dataset.for = id;
        node.dataset.shows = shows(answer);
        node.style.cssText = 'display:flex;flex-wrap:wrap;gap:.6em;align-items:center;justify-content:center;padding:1em 0 0;';
        const before = page.querySelector('.itemsViewSettingsContainer') || page.firstElementChild;
        if (before) before.before(node);
        else page.appendChild(node);
        const note = document.createElement('div');
        note.setAttribute('role', 'status');
        note.style.cssText = 'flex-basis:100%;text-align:center;opacity:.8;min-height:1.2em;';
        const button = (parent, text, type) => {
            const made = element('button', parent, text, 'margin:0;padding:.7em 1.3em;');
            made.type = type;
            made.className = 'raised emby-button';
            return made;
        };

        if (answer.searchBox) {
            const form = element('form', node, '', 'display:flex;gap:.5em;flex:0 1 34em;min-width:0;');
            const input = element('input', form, '', 'flex:1;min-width:0;padding:.6em .9em;border-radius:.4em;border:1px solid rgba(128,128,128,.5);background:rgba(128,128,128,.16);color:inherit;font:inherit;');
            input.type = 'search';
            input.placeholder = 'Search YouTube, or paste a link';
            input.setAttribute('aria-label', 'Search YouTube');
            input.maxLength = 1000;
            input.value = typed;
            input.addEventListener('input', () => { typed = input.value; });
            // Jellyfin's own keyboard handling would take keys as its shortcuts
            input.addEventListener('keydown', event => event.stopPropagation());
            const find = button(form, 'Search', 'submit');
            find.classList.add('button-submit');
            form.addEventListener('submit', async event => {
                event.preventDefault();
                const query = input.value.trim();
                if (!query || find.disabled) return;
                find.disabled = true;
                note.textContent = 'Searching YouTube…';
                try {
                    const me = await call('POST', 'YouTube/me/search', { Query: query });
                    // the address of one video leads to the video, anything else to a folder
                    const video = me?.opened?.itemId;
                    const folder = me?.opened?.folderId;
                    if (!video && !folder) throw new Error();
                    typed = '';
                    input.value = '';
                    note.textContent = '';
                    redraw();
                    // searched again from its own folder: drawing it anew was all there was to do
                    if (video) go(`#/details?id=${video}&serverId=${ApiClient.serverId()}`);
                    else if (plain(folder) !== id) go(address(folder));
                } catch (failed) {
                    note.textContent = await why(failed);
                }
                find.disabled = false;
            });
        }

        if (answer.term && !hovers()) {
            const remove = button(node, 'Delete this search', 'button');
            remove.classList.add('ytForget');
            remove.addEventListener('click', async () => {
                remove.disabled = true;
                try {
                    const done = await forget(id, answer.term);
                    if (!done) {
                        remove.disabled = false;
                        return;
                    }
                    stale();
                    // not "back" into a folder that is gone
                    window.location.replace(address(done.next));
                } catch (failed) {
                    note.textContent = await why(failed);
                    remove.disabled = false;
                }
            });
        }

        if (manager()) {
            const manage = button(node, 'Manage Channels', 'button');
            manage.classList.add('ytManage');
            // after a change the folders of creators have come or gone; once more when the plugin has put them in order
            manage.addEventListener('click', () => manager()(changed => {
                if (!changed) return;
                redraw();
                setTimeout(redraw, 8000);
            }));
        }

        node.appendChild(note);
    }

    // a card's buttons appear as the pointer comes over it
    new MutationObserver(cardButtons).observe(document.body, { childList: true, subtree: true });

    setInterval(() => {
        const user = window.ApiClient?.getCurrentUserId?.();
        const here = user ? place() : null;
        const key = here && `${user}:${here.id}`;
        const answer = key ? answers.get(key) : null;
        if (here && !asking && (!answer || Date.now() >= answer.until)) ask(key, here.id);

        const hinted = document.querySelector('.ytHint');
        if (answer?.show && here.id === plain(answer.channelId)) {
            if (!hinted) hint();
        } else {
            hinted?.remove();
        }

        const page = shownPage();
        const wanted = answer?.inside && here.list && (answer.searchBox || manager() || (answer.term && !hovers())) ? answer : null;
        for (const old of document.querySelectorAll('.ytBar')) {
            if (!wanted || old.parentElement.closest('.page') !== page || old.dataset.for !== here.id
                || old.dataset.shows !== shows(wanted)) old.remove();
        }
        if (wanted && page && !page.querySelector('.ytBar') && page.querySelector('.itemsViewSettingsContainer')) bar(page, wanted, here.id);
        cardButtons();

        const video = answer?.video && !here.list ? answer.video : null;
        for (const old of document.querySelectorAll('.ytFollow')) {
            if (!video || old.closest('.page') !== page || old.dataset.for !== here.id || old.dataset.shows !== `${video.following}`) {
                (old.closest('.ytFollowLine') || old).remove();
            }
        }
        // once the page has drawn its text
        if (video && page && !page.querySelector('.ytFollow') && page.querySelector('.itemName')?.textContent.trim()) followButton(page, video, here.id);
    }, 400);
})();
