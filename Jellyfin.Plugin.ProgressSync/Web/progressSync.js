// Progress Sync for Jellyfin: adds a "Sync progress" button to item detail pages.
// Loaded into jellyfin-web by the Progress Sync plugin through the File Transformation plugin.
(function () {
    'use strict';

    if (window.__progressSync) {
        return;
    }
    window.__progressSync = true;

    const LOG = '[ProgressSync]';
    const SUPPORTED = new Set(['Movie', 'Episode', 'Season', 'Series']);
    const hideStyles = document.createElement('style');
    hideStyles.textContent = '@keyframes ps-hide-spin{to{transform:rotate(360deg)}}'
        + '.ps-hide-spinner{display:inline-block;width:1em;height:1em;box-sizing:border-box;border:2px solid currentColor;border-right-color:transparent;border-radius:50%;animation:ps-hide-spin .8s linear infinite}'
        + '.ps-hide-spinner[hidden]{display:none}'
        + '.psHideMusic .material-icons[hidden],.psHideVideo .material-icons[hidden],.psHideSelected .material-icons[hidden]{display:none}'
        + '.ps-hide-status{position:absolute;width:1px;height:1px;overflow:hidden;clip-path:inset(50%);white-space:nowrap}'
        + '.psHideSelected[aria-busy="true"]{display:inline-flex;align-items:center}'
        + '.psHideSelected .ps-hide-status:not(:empty){position:static;width:auto;height:auto;overflow:visible;clip-path:none;margin-left:.5em}'
        + '@media(prefers-reduced-motion:reduce){.ps-hide-spinner{animation:none}}';
    document.head.appendChild(hideStyles);

    // jellyfin-web registers custom elements through the webcomponents v0 polyfill, which upgrades
    // elements created from markup. document.createElement(tag, { is }) throws under that polyfill.
    const BUTTON_HTML = '<button is="emby-button" type="button" class="button-flat btnProgressSync detailButton" title="Sync progress" aria-label="Sync progress">'
        + '<div class="detailButton-content"><span class="material-icons detailButton-icon sync" aria-hidden="true"></span></div></button>';

    const WATCH_STATUS_BUTTON_HTML = '<button is="emby-button" type="button" class="button-flat btnProgressSyncStatus detailButton" title="Watch status" aria-label="Watch status">'
        + '<div class="detailButton-content"><span class="material-icons detailButton-icon group" aria-hidden="true"></span></div></button>';

    const WATCH_STATUS_DIALOG_HTML = ''
        + '<div class="formDialogHeader">'
        + '<button is="paper-icon-button-light" class="btnCancel autoSize" tabindex="-1" title="Close"><span class="material-icons arrow_back" aria-hidden="true"></span></button>'
        + '<h3 class="formDialogHeaderTitle"></h3>'
        + '</div>'
        + '<div class="formDialogContent smoothScrollY">'
        + '<div class="dialogContentInner" style="padding-top:1em;">'
        + '<ul class="psWatchStatusList" style="list-style:none;padding:0;margin:0;"></ul>'
        + '<p class="psWatchStatusMessage" aria-live="polite">Loading…</p>'
        + '</div>'
        + '</div>';

    const DIALOG_HTML = ''
        + '<div class="formDialogHeader">'
        + '<button is="paper-icon-button-light" class="btnCancel autoSize" tabindex="-1" title="Close"><span class="material-icons arrow_back" aria-hidden="true"></span></button>'
        + '<h3 class="formDialogHeaderTitle"></h3>'
        + '</div>'
        + '<div class="formDialogContent smoothScrollY">'
        + '<div class="dialogContentInner dialog-content-centered" style="padding-top:1em;">'
        + '<h2 class="sectionTitle">Copy once</h2>'
        + '<div class="fieldDescription psCopyScope"></div>'
        + '<div class="selectContainer"><select is="emby-select" class="psCopyUser" label="Copy from"></select></div>'
        + '<button is="emby-button" type="button" class="raised button-submit block psCopy"><span>Copy to my account</span></button>'
        + '<h2 class="sectionTitle" style="margin-top:2em;">Keep in sync</h2>'
        + '<div class="fieldDescription psLinkScope"></div>'
        + '<div class="psLinks" style="margin:1em 0;"></div>'
        + '<div class="selectContainer"><select is="emby-select" class="psLinkUser" label="User"></select></div>'
        + '<div class="selectContainer"><select is="emby-select" class="psLinkMode" label="Mode">'
        + '<option value="Follow">Follow (their progress is copied to me)</option>'
        + '<option value="Mirror">Two-way</option>'
        + '</select></div>'
        + '<button is="emby-button" type="button" class="raised block psLink"><span>Link</span></button>'
        + '<p class="psStatus" aria-live="polite" style="min-height:1.5em;"></p>'
        + '</div>'
        + '</div>';

    const LINK_ROW_HTML = '<div class="psLinkRow" style="display:flex;align-items:center;gap:1em;margin:.5em 0;">'
        + '<span class="psLinkText" style="flex:1;"></span>'
        + '<button is="emby-button" type="button" class="raised psRemove"><span>Remove</span></button>'
        + '</div>';

    document.addEventListener('viewshow', onViewShow);
    queueMicrotask(initializeSeerrMusicSearch);

    let watchHistoryMenuEnabled = null;
    let watchHistoryMenuUserId = null;
    let watchHistoryMenuRequest = null;
    let watchHistoryDialogModule = null;
    let seerrMusicSearchModule = null;
    let dislikeButtonsEnabled = true;

    function removeWatchHistoryMenuLink() {
        document.getElementById('progressSyncWatchHistoryMenuLink')?.remove();
    }

    function setWatchHistoryMenuEnabled(enabled) {
        watchHistoryMenuEnabled = enabled;
        if (!enabled) {
            removeWatchHistoryMenuLink();
            return;
        }

        const menu = document.getElementById('app-user-menu');
        const settingsLink = menu && menu.querySelector('a[href="#/mypreferencesmenu"]');
        if (!settingsLink || menu.querySelector('#progressSyncWatchHistoryMenuLink')) {
            return;
        }

        const link = settingsLink.cloneNode(true);
        link.id = 'progressSyncWatchHistoryMenuLink';
        link.href = '#';

        const icon = link.querySelector('svg');
        if (icon) {
            const replacement = document.createElement('span');
            replacement.className = 'material-icons';
            replacement.setAttribute('aria-hidden', 'true');
            replacement.textContent = 'history';
            icon.replaceWith(replacement);
        }
        const text = link.querySelector('.MuiListItemText-primary');
        if (text) {
            text.textContent = 'Watch History';
        }

        link.addEventListener('click', function (event) {
            event.preventDefault();
            event.stopPropagation();
            menu.querySelector(':scope > .MuiBackdrop-root')?.click();
            openWatchHistoryMenu().catch(function (error) {
                console.warn(LOG, 'could not open Watch History', error);
            });
        });
        settingsLink.insertAdjacentElement('afterend', link);
    }

    function refreshWatchHistoryMenu() {
        const apiClient = window.ApiClient;
        if (!apiClient || typeof apiClient.getCurrentUserId !== 'function') {
            removeWatchHistoryMenuLink();
            return;
        }

        const userId = apiClient.getCurrentUserId();
        if (!userId) {
            watchHistoryMenuUserId = null;
            watchHistoryMenuEnabled = null;
            removeWatchHistoryMenuLink();
            return;
        }

        if (watchHistoryMenuUserId !== userId) {
            watchHistoryMenuUserId = userId;
            watchHistoryMenuEnabled = null;
        }
        if (watchHistoryMenuEnabled !== null) {
            if (watchHistoryMenuEnabled && !document.getElementById('progressSyncWatchHistoryMenuLink')) {
                setWatchHistoryMenuEnabled(true);
            }
            return;
        }
        if (watchHistoryMenuRequest) {
            return;
        }

        watchHistoryMenuRequest = apiClient.getJSON(apiClient.getUrl('ProgressSync/WatchHistoryMenu'))
            .then(function (settings) {
                if (apiClient.getCurrentUserId() === userId) {
                    setWatchHistoryMenuEnabled(settings.Enabled === true);
                    dislikeButtonsEnabled = settings.DislikeButtonsEnabled !== false;
                    if (!dislikeButtonsEnabled) {
                        document.querySelectorAll('.psHideMusic,.psHideVideo,.psHideSelected')
                            .forEach(function (button) { button.remove(); });
                    } else {
                        addMusicControls(document);
                        addSelectionHideControl(document);
                    }
                }
            })
            .catch(function (error) {
                console.warn(LOG, 'could not load Watch History menu setting', error);
                if (apiClient.getCurrentUserId() === userId) {
                    setWatchHistoryMenuEnabled(false);
                }
            })
            .finally(function () {
                watchHistoryMenuRequest = null;
                if (apiClient.getCurrentUserId() !== userId) {
                    refreshWatchHistoryMenu();
                }
            });
    }

    async function openWatchHistoryMenu() {
        const apiClient = window.ApiClient;
        const dialogHelper = window.Dashboard && window.Dashboard.dialogHelper;
        if (!apiClient || !dialogHelper) {
            throw new Error('Jellyfin dialog support is unavailable.');
        }

        if (!watchHistoryDialogModule) {
            watchHistoryDialogModule = import(apiClient.getUrl('ProgressSync/WatchHistoryMenuScript'));
        }
        let module;
        try {
            module = await watchHistoryDialogModule;
        } catch (error) {
            watchHistoryDialogModule = null;
            throw error;
        }
        module.default(apiClient, dialogHelper);
    }

    function initializeSeerrMusicSearch() {
        const apiClient = window.ApiClient;
        if (!apiClient || typeof apiClient.getUrl !== 'function') {
            return;
        }

        if (!seerrMusicSearchModule) {
            seerrMusicSearchModule = import(apiClient.getUrl('ProgressSync/SeerrMusicSearchScript'));
        }
        seerrMusicSearchModule
            .then(module => module.default())
            .catch(error => {
                seerrMusicSearchModule = null;
                console.warn(LOG, 'could not load SeerrNG music search', error);
            });
    }

    let musicControlsPending = false;
    const musicControlRoots = new Set();
    const menuObserver = new MutationObserver(function (mutations) {
        refreshWatchHistoryMenu();
        for (const mutation of mutations) {
            if (mutation.target.matches && mutation.target.matches(
                '.nowPlayingBarUserDataButtons, .nowPlayingPageUserDataButtons')) {
                musicControlRoots.add(mutation.target);
            }
            for (const node of mutation.addedNodes) {
                if (node.nodeType === 1) musicControlRoots.add(node);
            }
        }
        if (!musicControlRoots.size) return;
        if (!musicControlsPending) {
            musicControlsPending = true;
            requestAnimationFrame(function () {
                musicControlsPending = false;
                for (const root of musicControlRoots) {
                    addMusicControls(root);
                    addSelectionHideControl(root);
                }
                musicControlRoots.clear();
            });
        }
    });
    menuObserver.observe(document.body, { childList: true, subtree: true });
    refreshWatchHistoryMenu();
    addMusicControls(document);
    addSelectionHideControl(document);
    window.addEventListener('progressSync:watchHistoryMenuChanged', function (event) {
        setWatchHistoryMenuEnabled(Boolean(event.detail && event.detail.Enabled));
        if (event.detail && typeof event.detail.DislikeButtonsEnabled === 'boolean') {
            dislikeButtonsEnabled = event.detail.DislikeButtonsEnabled;
            if (!dislikeButtonsEnabled) {
                document.querySelectorAll('.psHideMusic,.psHideVideo,.psHideSelected')
                    .forEach(function (button) { button.remove(); });
            } else {
                addMusicControls(document);
                addSelectionHideControl(document);
            }
        }
    });

    // The script is deferred; handle a details view that is already visible (e.g. hard reload on #/details).
    queueMicrotask(function () {
        const view = document.querySelector('#itemDetailPage:not(.hide)');
        if (view) {
            handleView(view, idFromHash());
        }
    });

    function onViewShow(e) {
        const view = e.target;
        initializeSeerrMusicSearch();
        if (!(view instanceof HTMLElement)) {
            return;
        }

        if (view.id !== 'itemDetailPage') {
            return;
        }

        const params = e.detail && e.detail.params;
        handleView(view, (params && params.id) || idFromHash());
    }

    function idFromHash() {
        const query = window.location.hash.split('?')[1] || '';
        return new URLSearchParams(query).get('id');
    }

    function fromHtml(html) {
        const template = document.createElement('template');
        template.innerHTML = html;
        return template.content.firstElementChild;
    }

    function sameItemId(first, second) {
        return first && second && String(first).replace(/-/g, '').toLowerCase()
            === String(second).replace(/-/g, '').toLowerCase();
    }

    function isCurrentServer(element) {
        const apiClient = window.ApiClient;
        return !element.dataset.serverid || !apiClient || typeof apiClient.serverId !== 'function'
            || element.dataset.serverid === apiClient.serverId();
    }

    function showMusicError(error, video) {
        console.warn(LOG, 'could not hide ' + (video ? 'video' : 'music'), error);
        if (window.Dashboard && typeof window.Dashboard.alert === 'function') {
            window.Dashboard.alert('Could not confirm hiding this ' + (video ? 'title' : 'music') + ' ('
                + errorText(error) + '). Check ' + (video ? 'Hidden movies and series' : 'Hidden music')
                + ' in Watch History before retrying.');
        }
    }

    function hideIndicator(button, icon) {
        const spinner = document.createElement('span');
        spinner.className = 'ps-hide-spinner';
        spinner.hidden = true;
        spinner.setAttribute('aria-hidden', 'true');
        const status = document.createElement('span');
        status.className = 'ps-hide-status';
        status.setAttribute('role', 'status');
        status.setAttribute('aria-live', 'polite');
        button.append(spinner, status);
        return function (text) {
            const loading = Boolean(text);
            button.setAttribute('aria-busy', String(loading));
            icon.hidden = loading;
            spinner.hidden = !loading;
            status.textContent = text || '';
        };
    }

    function musicHideButton(getItemId, removeAfterHide, getPlayback, video) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'paper-icon-button-light ' + (video ? 'psHideVideo' : 'psHideMusic');
        button.title = 'Hide for me';
        button.setAttribute('aria-label', 'Hide for me');
        button.setAttribute('data-action', 'none');
        const icon = document.createElement('span');
        icon.className = 'material-icons';
        icon.textContent = 'thumb_down';
        icon.setAttribute('aria-hidden', 'true');
        button.appendChild(icon);
        const setLoading = hideIndicator(button, icon);
        button.addEventListener('click', async function (event) {
            event.preventDefault();
            event.stopPropagation();
            const apiClient = window.ApiClient;
            const itemId = getItemId();
            if (!apiClient || !itemId || button.disabled) return;
            const userId = apiClient.getCurrentUserId();
            let hidden = false;
            button.disabled = true;
            try {
                if (!await confirmAsync('Are you sure you want to hide this item for your account?', 'Hide for me')) return;
                if (window.ApiClient !== apiClient || !sameItemId(userId, apiClient.getCurrentUserId())
                    || !sameItemId(itemId, getItemId())) {
                    window.Dashboard.alert('The current user or item changed. Please try again.');
                    return;
                }
                setLoading('Hiding item…');
                await apiClient.ajax({
                    type: 'POST',
                    url: apiClient.getUrl('ProgressSync/' + (video ? 'PersonalVideoVisibility/' : 'PersonalMusicVisibility/')
                        + encodeURIComponent(itemId))
                });
                if (window.ApiClient !== apiClient || !sameItemId(userId, apiClient.getCurrentUserId())) return;
                if (video) {
                    hidden = true;
                    button.title = 'Hidden for me';
                    button.setAttribute('aria-label', 'Hidden for me');
                    if (removeAfterHide) {
                        removeAfterHide();
                    } else if (window.Dashboard && typeof window.Dashboard.alert === 'function') {
                        window.Dashboard.alert('Hidden for you. To restore it, open Hidden movies and series in Watch History.');
                    }
                    return;
                }
                skipHiddenMusic(apiClient, userId, itemId, getPlayback);
                if (removeAfterHide) removeAfterHide();
            } catch (error) {
                showMusicError(error, video);
            } finally {
                setLoading('');
                button.disabled = hidden;
            }
        });
        return button;
    }

    function skipHiddenMusic(apiClient, userId, itemId, getPlayback) {
        const bar = !getPlayback && document.querySelector('.nowPlayingBar:not(.hide)');
        const playback = getPlayback ? getPlayback() : bar && {
            root: bar,
            playingSelector: '.nowPlayingBarUserDataButtons [data-itemtype="Audio"]',
            nextSelector: '.nextTrackButton',
            stopSelector: '.stopButton'
        };
        const playing = playback && playback.root.querySelector(playback.playingSelector);
        if (playing && isCurrentServer(playing) && sameItemId(itemId, playing.dataset.id)) {
            const next = playback.root.querySelector(playback.nextSelector);
            if (next && !next.disabled) {
                next.click();
                setTimeout(function () {
                    if (window.ApiClient === apiClient && sameItemId(userId, apiClient.getCurrentUserId())) {
                        stopIfStillPlaying(playback, itemId);
                    }
                }, 3000);
            } else {
                stopIfStillPlaying(playback, itemId);
            }
        }
    }

    function stopIfStillPlaying(playback, itemId) {
        const playing = playback.root.querySelector(playback.playingSelector);
        if (!playing || !isCurrentServer(playing) || !sameItemId(itemId, playing.dataset.id)) return;
        const stop = playback.root.querySelector(playback.stopSelector);
        if (stop && !stop.disabled) {
            stop.click();
        } else if (window.Dashboard && typeof window.Dashboard.alert === 'function') {
            window.Dashboard.alert('Music hidden, but playback could not be skipped. Please stop or skip it manually.');
        } else {
            console.warn(LOG, 'music was hidden but the current playback could not be skipped');
        }
    }

    function addMusicControls(root) {
        if (!dislikeButtonsEnabled) return;
        if (!window.ApiClient || !window.ApiClient.getCurrentUserId()) return;
        const selector = '.card[data-type="Audio"][data-id],.card[data-type="MusicAlbum"][data-id],'
            + '.card[data-type="Movie"][data-id],.card[data-type="Series"][data-id],'
            + '.listItem[data-type="Audio"][data-id],.listItem[data-type="MusicAlbum"][data-id]';
        const items = Array.from(root.querySelectorAll(selector));
        if (root.matches && root.matches(selector)) items.unshift(root);
        for (const item of items) {
            const video = item.dataset.type === 'Movie' || item.dataset.type === 'Series';
            if (item.tagName === 'BUTTON' || !isCurrentServer(item)
                || item.querySelector(video ? '.psHideVideo' : '.psHideMusic')) continue;
            const target = item.querySelector('.cardOverlayButton-br') || item.querySelector('.listItem-content')
                || item.querySelector('.cardBox') || item;
            target.appendChild(musicHideButton(() => item.dataset.id, () => item.remove(), null, video));
        }

        addMusicPlaybackControls();
    }

    function addSelectionHideControl(root) {
        if (!dislikeButtonsEnabled) return;
        const panels = Array.from(root.querySelectorAll('.selectionCommandsPanel'));
        if (root.matches && root.matches('.selectionCommandsPanel')) panels.unshift(root);
        for (const panel of panels) {
            if (panel.querySelector('.psHideSelected')) continue;
            const button = document.createElement('button');
            button.type = 'button';
            button.className = 'paper-icon-button-light autoSize psHideSelected';
            button.title = 'Hide selected for me';
            button.setAttribute('aria-label', button.title);
            const icon = document.createElement('span');
            icon.className = 'material-icons';
            icon.textContent = 'thumb_down';
            icon.setAttribute('aria-hidden', 'true');
            button.appendChild(icon);
            const setLoading = hideIndicator(button, icon);
            button.addEventListener('click', async function () {
                const apiClient = window.ApiClient;
                if (!apiClient || button.disabled) return;
                const userId = apiClient.getCurrentUserId();
                if (!userId) return;
                const selected = Array.from(document.querySelectorAll('.itemSelectionPanel .chkItemSelect:checked'))
                    .map(input => input.closest('[data-id]'))
                    .filter(item => item && item.dataset.id);
                const otherServers = selected.filter(item => !isCurrentServer(item)).length;
                const items = [...new Map(selected.filter(isCurrentServer).map(item => [item.dataset.id, item])).values()];
                if (!items.length) {
                    window.Dashboard.alert('No selected items on the current server.');
                    return;
                }
                button.disabled = true;
                let hidden = 0;
                let failed = 0;
                try {
                    if (!await confirmAsync('Are you sure you want to hide ' + items.length + ' selected item(s) for your account? Unsupported items will be skipped.', 'Hide selected items')) return;
                    if (window.ApiClient !== apiClient || !sameItemId(userId, apiClient.getCurrentUserId())) {
                        window.Dashboard.alert('The current user changed. Please try again.');
                        return;
                    }
                    setLoading('Preparing ' + items.length + ' item(s)…');
                    const resolved = await Promise.all(items.map(async function (element) {
                        try {
                            const item = await apiClient.getItem(userId, element.dataset.id);
                            return { element, item };
                        } catch (error) {
                            console.warn(LOG, 'could not load selected item', error);
                            failed++;
                            return null;
                        }
                    }));
                    const supported = resolved.filter(entry => entry && entry.item
                        && ['Audio', 'MusicAlbum', 'Movie', 'Series'].includes(entry.item.Type));
                    const unsupported = resolved.filter(entry => entry && (!entry.item
                        || !['Audio', 'MusicAlbum', 'Movie', 'Series'].includes(entry.item.Type))).length;
                    supported.sort((a, b) => Number(a.item.Type === 'MusicAlbum') - Number(b.item.Type === 'MusicAlbum'));
                    for (const [index, entry] of supported.entries()) {
                        if (window.ApiClient !== apiClient || !sameItemId(userId, apiClient.getCurrentUserId())) {
                            failed += supported.length - index;
                            break;
                        }
                        setLoading('Hiding ' + (index + 1) + ' of ' + supported.length + '…');
                        const video = entry.item.Type === 'Movie' || entry.item.Type === 'Series';
                        try {
                            await apiClient.ajax({
                                type: 'POST',
                                url: apiClient.getUrl('ProgressSync/' + (video ? 'PersonalVideoVisibility/' : 'PersonalMusicVisibility/')
                                    + encodeURIComponent(entry.item.Id))
                            });
                            hidden++;
                            if (window.ApiClient === apiClient && sameItemId(userId, apiClient.getCurrentUserId())) {
                                if (entry.item.Type === 'Audio') skipHiddenMusic(apiClient, userId, entry.item.Id);
                                entry.element.remove();
                            }
                        } catch (error) {
                            failed++;
                            console.warn(LOG, 'could not hide selected item', error);
                        }
                    }
                    window.Dashboard.alert('Hidden ' + hidden + ' item(s).'
                        + (unsupported ? ' ' + unsupported + ' unsupported item(s) were not hidden.' : '')
                        + (otherServers ? ' ' + otherServers + ' item(s) on other servers were not hidden.' : '')
                        + (failed ? ' ' + failed + ' item(s) could not be confirmed hidden; check Watch History before retrying.' : ''));
                    if (window.ApiClient === apiClient && sameItemId(userId, apiClient.getCurrentUserId())) {
                        panel.querySelector('.btnCloseSelectionPanel')?.click();
                    }
                } finally {
                    setLoading('');
                    button.disabled = false;
                }
            });
            panel.appendChild(button);
        }
    }

    function addMusicPlaybackControls() {
        for (const page of document.querySelectorAll('#nowPlayingPage')) {
            const target = page.querySelector('.nowPlayingInfoButtons');
            if (!target) continue;
            const playback = {
                root: page,
                playingSelector: '.nowPlayingPageUserDataButtons [data-itemtype="Audio"]',
                nextSelector: '.btnNextTrack',
                stopSelector: '.btnStop'
            };
            const playing = page.querySelector(playback.playingSelector);
            let button = target.querySelector('.psHideMusic');
            if (!button) {
                button = musicHideButton(function () {
                    const current = page.querySelector(playback.playingSelector);
                    return current && isCurrentServer(current) && current.dataset.id;
                }, null, () => playback);
                button.classList.add('autoSize');
                target.appendChild(button);
            }
            const canHide = playing && isCurrentServer(playing);
            if (button.hidden === Boolean(canHide)) {
                button.hidden = !canHide;
                button.style.display = canHide ? '' : 'none';
            }
        }

        const bar = document.querySelector('.nowPlayingBar');
        if (bar && !bar.querySelector('.psHideMusic')) {
            const target = bar.querySelector('.nowPlayingBarRight');
            if (target) {
                const button = musicHideButton(function () {
                    const playing = bar.querySelector('.nowPlayingBarUserDataButtons [data-itemtype="Audio"]');
                    return playing && isCurrentServer(playing) && playing.dataset.id;
                });
                button.addEventListener('click', function (event) { event.stopPropagation(); });
                target.appendChild(button);
            }
        }
        if (bar) {
            const button = bar.querySelector('.psHideMusic');
            const playing = bar.querySelector('.nowPlayingBarUserDataButtons [data-itemtype="Audio"]');
            const canHide = playing && isCurrentServer(playing);
            if (button && button.hidden === Boolean(canHide)) {
                button.hidden = !canHide;
                button.style.display = canHide ? '' : 'none';
            }
        }
    }

    async function handleView(view, itemId) {
        try {
            const bar = view.querySelector('.mainDetailButtons');
            // A view never changes item id (jellyfin-web creates a new view per navigation),
            // so an existing button is always for this item.
            if (!itemId || !window.ApiClient || !bar || bar.querySelector('.btnProgressSync')) {
                return;
            }

            const apiClient = window.ApiClient;
            const item = await apiClient.getItem(apiClient.getCurrentUserId(), itemId);
            if (item && (item.Type === 'Audio' || item.Type === 'MusicAlbum')) {
                if (!bar.querySelector('.psHideMusic')) {
                    const button = musicHideButton(() => item.Id);
                    button.classList.add('detailButton');
                    bar.insertBefore(button, bar.querySelector('.btnMoreCommands'));
                }
                return;
            }
            if (!item || !SUPPORTED.has(item.Type) || bar.querySelector('.btnProgressSync')) {
                return;
            }

            if ((item.Type === 'Movie' || item.Type === 'Series') && !bar.querySelector('.psHideVideo')) {
                const hideButton = musicHideButton(() => item.Id, null, null, true);
                hideButton.classList.add('detailButton');
                bar.insertBefore(hideButton, bar.querySelector('.btnMoreCommands'));
            }

            const button = fromHtml(BUTTON_HTML);
            let opening = false;
            button.addEventListener('click', function () {
                if (opening) {
                    return;
                }
                opening = true;
                openDialog(item).catch(function (err) {
                    console.warn(LOG, 'dialog failed', err);
                }).finally(function () {
                    opening = false;
                });
            });
            bar.insertBefore(button, bar.querySelector('.btnMoreCommands'));

            if (item.Type === 'Movie' || item.Type === 'Episode') {
                const statusButton = fromHtml(WATCH_STATUS_BUTTON_HTML);
                statusButton.addEventListener('click', function () {
                    openWatchStatus(item).catch(function (err) {
                        console.warn(LOG, 'watch status failed', err);
                    });
                });
                bar.insertBefore(statusButton, bar.querySelector('.btnMoreCommands'));
            }
        } catch (err) {
            console.warn(LOG, 'could not add button', err);
        }
    }

    function scopeLabels(type) {
        switch (type) {
            case 'Movie':
                return { copy: 'this movie', link: 'this movie' };
            case 'Episode':
                return { copy: 'this episode', link: 'the whole series' };
            case 'Season':
                return { copy: 'this season\'s episodes', link: 'the whole series' };
            default:
                return { copy: 'all episodes of this series', link: 'the whole series' };
        }
    }

    function confirmAsync(message, title) {
        // Dashboard.confirm is callback based and returns undefined.
        return new Promise(function (resolve) {
            window.Dashboard.confirm(message, title, resolve);
        });
    }

    function errorText(err) {
        return err && typeof err.status === 'number' ? 'HTTP ' + err.status : 'network error';
    }

    function fillUsers(select, users) {
        select.innerHTML = '';
        for (const user of users) {
            const option = document.createElement('option');
            option.value = user.Id;
            option.text = user.Name;
            select.appendChild(option);
        }
    }

    function selectedName(select) {
        const option = select.options[select.selectedIndex];
        return option ? option.text : '';
    }

    async function openWatchStatus(item) {
        const apiClient = window.ApiClient;
        const dialogHelper = window.Dashboard && window.Dashboard.dialogHelper;
        if (!dialogHelper) {
            console.warn(LOG, 'Dashboard.dialogHelper not available');
            return;
        }

        const dlg = dialogHelper.createDialog({ removeOnClose: true, size: 'small', scrollY: true });
        dlg.classList.add('formDialog');
        dlg.innerHTML = WATCH_STATUS_DIALOG_HTML;
        dlg.querySelector('.formDialogHeaderTitle').textContent = 'Watch status: ' + item.Name;
        dlg.querySelector('.btnCancel').addEventListener('click', function () {
            dialogHelper.close(dlg);
        });
        dialogHelper.open(dlg);

        const list = dlg.querySelector('.psWatchStatusList');
        const message = dlg.querySelector('.psWatchStatusMessage');
        try {
            const statuses = await apiClient.getJSON(
                apiClient.getUrl('ProgressSync/Items/' + item.Id + '/WatchStatus'));
            list.innerHTML = '';
            for (const status of statuses) {
                const row = document.createElement('li');
                row.style.cssText = 'display:flex;justify-content:space-between;gap:1em;padding:.6em 0;border-bottom:1px solid rgba(255,255,255,.12);';
                const name = document.createElement('span');
                name.textContent = status.UserName;
                const state = document.createElement('span');
                if (!status.CanAccess) {
                    state.textContent = 'Unavailable';
                } else if (status.Played) {
                    state.textContent = 'Watched';
                } else if (status.InProgress) {
                    state.textContent = typeof status.ProgressPercent !== 'number'
                        ? 'In progress'
                        : 'In progress (' + status.ProgressPercent + '%)';
                } else {
                    state.textContent = 'Unwatched';
                }
                row.appendChild(name);
                row.appendChild(state);
                list.appendChild(row);
            }
            message.textContent = statuses.length === 0 ? 'No enabled users found.' : '';
        } catch (err) {
            message.textContent = 'Could not load watch status (' + errorText(err) + ').';
            console.warn(LOG, 'could not load watch status', err);
        }
    }

    async function openDialog(item) {
        const apiClient = window.ApiClient;
        const dialogHelper = window.Dashboard && window.Dashboard.dialogHelper;
        if (!dialogHelper) {
            console.warn(LOG, 'Dashboard.dialogHelper not available');
            return;
        }

        const me = apiClient.getCurrentUserId();
        const users = (await apiClient.getUsers({ isDisabled: false }))
            .filter(function (u) { return u.Id !== me; })
            .sort(function (a, b) { return a.Name.localeCompare(b.Name); });
        const labels = scopeLabels(item.Type);

        const dlg = dialogHelper.createDialog({ removeOnClose: true, size: 'small', scrollY: false });
        dlg.classList.add('formDialog');
        dlg.innerHTML = DIALOG_HTML;

        const $ = function (selector) { return dlg.querySelector(selector); };
        const status = $('.psStatus');
        const copyUser = $('.psCopyUser');
        const linkUser = $('.psLinkUser');
        const linkMode = $('.psLinkMode');
        let busy = false;
        let changed = false;

        // The status line sits below the forms; keep it in view after each action (small screens).
        function setStatus(text) {
            status.textContent = text;
            if (text) {
                status.scrollIntoView({ block: 'nearest' });
            }
        }

        $('.formDialogHeaderTitle').textContent = 'Sync progress: ' + item.Name;
        $('.psCopyScope').textContent = 'Copy watch progress for ' + labels.copy
            + ' from another user to your account (resume position, watched state, play count, last played).';
        $('.psLinkScope').textContent = 'Keep ' + labels.link + ' in sync with another user. '
            + 'Follow copies their progress to you; two-way copies in both directions.';
        fillUsers(copyUser, users);
        fillUsers(linkUser, users);
        if (users.length === 0) {
            setStatus('No other users on this server.');
            $('.psCopy').hidden = true;
            $('.psLink').hidden = true;
        }

        // Buttons are never disabled (that would drop TV focus); a busy flag ignores repeat clicks.
        async function run(action) {
            if (busy) {
                return;
            }
            busy = true;
            try {
                await action();
            } catch (err) {
                setStatus('Failed: ' + errorText(err));
                console.warn(LOG, err);
            } finally {
                busy = false;
            }
        }

        async function loadLinks() {
            const links = await apiClient.getJSON(apiClient.getUrl('ProgressSync/Items/' + item.Id + '/Links'));
            const container = $('.psLinks');
            container.innerHTML = '';
            if (links.length === 0) {
                container.textContent = 'No links yet.';
                return;
            }

            for (const link of links) {
                const row = fromHtml(LINK_ROW_HTML);
                row.querySelector('.psLinkText').textContent = link.Mode === 'Mirror'
                    ? 'Two-way with ' + link.PartnerName
                    : 'Following ' + link.PartnerName;
                if (link.IsEpisodeOnly) {
                    row.querySelector('.psLinkText').textContent += ' (this episode only)';
                }
                const remove = row.querySelector('.psRemove');
                if (link.CanRemove) {
                    remove.addEventListener('click', function () {
                        run(async function () {
                            setStatus('Working…');
                            await apiClient.ajax({ type: 'DELETE', url: apiClient.getUrl('ProgressSync/Links/' + link.Id) });
                            setStatus('Link removed.' + await refreshLinks());
                        });
                    });
                } else {
                    remove.remove();
                }
                container.appendChild(row);
            }
        }

        // Refreshes the link list after a change without turning a successful change into "Failed".
        async function refreshLinks() {
            try {
                await loadLinks();
                return '';
            } catch (err) {
                console.warn(LOG, 'could not refresh links', err);
                return ' (Could not refresh the list.)';
            }
        }

        $('.btnCancel').addEventListener('click', function () {
            dialogHelper.close(dlg);
        });

        $('.psCopy').addEventListener('click', function () {
            run(async function () {
                const userId = copyUser.value;
                if (!userId) {
                    return;
                }
                const confirmed = await confirmAsync(
                    'This replaces your watch progress for ' + labels.copy + ' with ' + selectedName(copyUser) + '\'s. Continue?',
                    'Copy progress');
                if (!confirmed) {
                    return;
                }
                setStatus('Working…');
                changed = true;
                const result = await apiClient.ajax({
                    type: 'POST',
                    url: apiClient.getUrl('ProgressSync/Items/' + item.Id + '/CopyFrom/' + userId),
                    dataType: 'json'
                });
                setStatus('Updated ' + result.Updated + ' of ' + result.Total + ' items.'
                    + (result.Skipped > 0 ? ' ' + result.Skipped + ' skipped (not available to one of you).' : ''));
            });
        });

        $('.psLink').addEventListener('click', function () {
            run(async function () {
                const userId = linkUser.value;
                if (!userId) {
                    return;
                }
                const confirmed = await confirmAsync(
                    'Your progress for ' + labels.link + ' will first be replaced with ' + selectedName(linkUser) + '\'s, then kept in sync. Continue?',
                    'Keep in sync');
                if (!confirmed) {
                    return;
                }
                setStatus('Working…');
                changed = true;
                const result = await apiClient.ajax({
                    type: 'POST',
                    url: apiClient.getUrl('ProgressSync/Items/' + item.Id + '/Links'),
                    data: JSON.stringify({ PartnerUserId: userId, Mode: linkMode.value }),
                    contentType: 'application/json',
                    dataType: 'json'
                });
                const copy = result.InitialCopy;
                const listNote = await refreshLinks();
                setStatus((copy
                    ? 'Linked. Updated ' + copy.Updated + ' of ' + copy.Total + ' items.'
                    : 'Linked, but copying the current progress failed: ' + result.InitialCopyError) + listNote);
            });
        });

        try {
            await loadLinks();
        } catch (err) {
            console.warn(LOG, 'could not load links', err);
            $('.psLinks').textContent = 'Could not load links (' + errorText(err) + ').';
        }

        // Core only refreshes the current item's play buttons on UserDataChanged, not season lists,
        // the series header or Next Up, so reload once after a change.
        dialogHelper.open(dlg).then(function () {
            if (changed) {
                window.location.reload();
            }
        });
    }
})();
