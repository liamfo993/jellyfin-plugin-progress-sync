const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../Jellyfin.Plugin.ProgressSync/Web/progressSync.js'), 'utf8');

function setup(ajax) {
    let playingId = 'song-a';
    let pagePlayingId = null;
    let pagePlayingType = 'Audio';
    let pageButton;
    let pageSkips = 0;
    let pageStops = 0;
    let skips = 0;
    let stops = 0;
    const timers = [];
    const alerts = [];
    const confirmations = [];
    let confirm = (_, __, callback) => callback(true);
    let detailItem;
    let selectedItems = [];
    const next = { click() { skips++; } };
    const bar = {
        querySelector(selector) {
            if (selector.includes('data-itemtype')) return playingId ? { dataset: { id: playingId } } : null;
            if (selector === '.nextTrackButton') return next;
            if (selector === '.stopButton') return { click() { stops++; } };
            return null;
        }
    };
    const pageTarget = {
        querySelector(selector) { return selector === '.psHideMusic' ? pageButton : null; },
        appendChild(button) { pageButton = button; }
    };
    const page = {
        querySelector(selector) {
            if (selector === '.nowPlayingInfoButtons') return pageTarget;
            if (selector.includes('data-itemtype')) return pagePlayingId && pagePlayingType === 'Audio'
                ? { dataset: { id: pagePlayingId } } : null;
            if (selector === '.btnNextTrack') return { click() { pageSkips++; } };
            if (selector === '.btnStop') return { click() { pageStops++; } };
            return null;
        }
    };
    const document = {
        body: {},
        head: { appendChild() {} },
        addEventListener() {},
        getElementById() { return null; },
        querySelector(selector) { return selector === '.nowPlayingBar:not(.hide)' ? bar : null; },
        querySelectorAll(selector) {
            if (selector === '#nowPlayingPage') return [page];
            if (selector === '.itemSelectionPanel .chkItemSelect:checked') return selectedItems.map(item => ({ closest: () => item }));
            return [];
        },
        createElement(tag) {
            if (tag === 'template') {
                return {
                    content: {},
                    set innerHTML(html) {
                        this.content.firstElementChild = document.createElement('button');
                        this.content.firstElementChild.className = html.includes('btnProgressSyncStatus')
                            ? 'btnProgressSyncStatus' : 'btnProgressSync';
                    }
                };
            }
            return {
                children: [], listeners: {}, dataset: {}, style: {}, hidden: false, attributes: {},
                classList: { add() {} },
                setAttribute(name, value) { this.attributes[name] = value; },
                appendChild(child) { this.children.push(child); },
                append(...children) { this.children.push(...children); },
                addEventListener(event, handler) { this.listeners[event] = handler; }
            };
        }
    };
    const apiClient = {
        getCurrentUserId: () => 'user',
        getUrl: route => route,
        getItem: async (_, id) => typeof detailItem === 'function' ? detailItem(id) : detailItem,
        getJSON: async () => ({ Enabled: false }),
        ajax
    };
    const window = {
        ApiClient: apiClient,
        Dashboard: {
            alert: text => alerts.push(text),
            confirm(message, title, callback) { confirmations.push({ message, title }); confirm(message, title, callback); }
        },
        addEventListener() {}
    };
    vm.runInNewContext(source.replace('})();', 'window.testMusicHideButton = musicHideButton; window.testAddMusicControls = addMusicControls; window.testAddSelectionHideControl = addSelectionHideControl; window.testHandleView = handleView;\n})();'), {
        window, document, console, URLSearchParams, MutationObserver: class { observe() {} },
        queueMicrotask() {}, requestAnimationFrame() {}, setTimeout(callback) { timers.push(callback); }
    });
    return {
        button: window.testMusicHideButton(() => 'song-a'),
        addControls: window.testAddMusicControls,
        addSelectionHideControl: window.testAddSelectionHideControl,
        handleView: window.testHandleView,
        setDetailItem(item) { detailItem = item; },
        setSelected(items) { selectedItems = items; },
        setConfirm(handler) { confirm = handler; },
        get pageButton() { return pageButton; },
        setPagePlaying(id, type = 'Audio') { pagePlayingId = id; pagePlayingType = type; },
        setPlaying(id) { playingId = id; },
        get skips() { return skips; },
        get stops() { return stops; },
        get pageSkips() { return pageSkips; },
        get pageStops() { return pageStops; },
        runTimers() { timers.splice(0).forEach(callback => callback()); },
        alerts,
        confirmations
    };
}

test('cancelling an individual hide leaves the item and playback unchanged', async () => {
    const requests = [];
    const ui = setup(async request => { requests.push(request); });
    ui.setConfirm((_, __, callback) => callback(false));
    await click(ui.button);
    assert.equal(ui.confirmations.length, 1);
    assert.equal(requests.length, 0);
    assert.equal(ui.skips, 0);
    assert.equal(ui.button.disabled, false);
});

test('a pending confirmation cannot start a second hide', async () => {
    const requests = [];
    const ui = setup(async request => { requests.push(request); });
    let answer;
    ui.setConfirm((_, __, callback) => { answer = callback; });
    const pending = click(ui.button);
    assert.equal(ui.button.children[1].hidden, true);
    await click(ui.button);
    assert.equal(ui.confirmations.length, 1);
    answer(true);
    await pending;
    assert.equal(requests.length, 1);
});

test('individual hide displays progress until success or failure', async () => {
    for (const fail of [false, true]) {
        let finish;
        const ui = setup(() => new Promise((resolve, reject) => {
            finish = () => fail ? reject({ status: 500 }) : resolve();
        }));
        const pending = click(ui.button);
        await Promise.resolve();
        assert.equal(ui.button.disabled, true);
        assert.equal(ui.button.attributes['aria-busy'], 'true');
        assert.equal(ui.button.children[0].hidden, true);
        assert.equal(ui.button.children[1].hidden, false);
        assert.equal(ui.button.children[2].textContent, 'Hiding item…');
        await click(ui.button);
        assert.equal(ui.confirmations.length, 1);
        finish();
        await pending;
        assert.equal(ui.button.disabled, false);
        assert.equal(ui.button.attributes['aria-busy'], 'false');
        assert.equal(ui.button.children[0].hidden, false);
        assert.equal(ui.button.children[1].hidden, true);
        assert.equal(ui.button.children[2].textContent, '');
    }
});

test('a changing current track is not hidden after confirmation', async () => {
    const requests = [];
    const ui = setup(async request => { requests.push(request); });
    let answer;
    ui.setConfirm((_, __, callback) => { answer = callback; });
    ui.setPagePlaying('first');
    ui.addControls({ querySelectorAll: () => [] });
    const action = click(ui.pageButton);
    ui.setPagePlaying('second');
    answer(true);
    await action;
    assert.equal(requests.length, 0);
    assert.match(ui.alerts[0], /item changed/);
    assert.equal(ui.pageButton.disabled, false);
});

test('multi-select hides supported items and reports unsupported and failed items', async () => {
    const requests = [];
    const ui = setup(async request => {
        requests.push(request.url);
        if (request.url.endsWith('/movie')) throw { status: 500 };
    });
    const types = { album: 'MusicAlbum', 'song-a': 'Audio', movie: 'Movie', episode: 'Episode' };
    ui.setDetailItem(id => ({ Id: id, Type: types[id] }));
    const items = Object.keys(types).map(id => ({
        dataset: { id }, removed: false, remove() { this.removed = true; }
    }));
    ui.setSelected(items);
    let button;
    let closed = false;
    const panel = {
        matches: selector => selector === '.selectionCommandsPanel',
        querySelectorAll: () => [],
        querySelector: selector => selector === '.psHideSelected' ? button
            : selector === '.btnCloseSelectionPanel' ? { click() { closed = true; } } : null,
        appendChild: child => { button = child; }
    };
    ui.addSelectionHideControl(panel);
    ui.setConfirm((_, __, callback) => callback(false));
    await button.listeners.click();
    assert.equal(requests.length, 0);
    assert.equal(closed, false);
    assert.equal(button.disabled, false);
    ui.setConfirm((_, __, callback) => callback(true));
    await button.listeners.click();
    assert.match(ui.confirmations[1].message, /4 selected/);
    assert.deepEqual(requests, [
        'ProgressSync/PersonalMusicVisibility/song-a',
        'ProgressSync/PersonalVideoVisibility/movie',
        'ProgressSync/PersonalMusicVisibility/album'
    ]);
    assert.equal(items[0].removed, true);
    assert.equal(items[1].removed, true);
    assert.equal(items[2].removed, false);
    assert.equal(items[3].removed, false);
    assert.equal(closed, true);
    assert.equal(ui.skips, 1);
    ui.runTimers();
    assert.equal(ui.stops, 1);
    assert.match(ui.alerts[0], /Hidden 2 item/);
    assert.match(ui.alerts[0], /1 unsupported/);
    assert.match(ui.alerts[0], /1 item\(s\) could not/);
});

test('multi-select shows progress while resolving and hiding items, then restores the control', async () => {
    let resolveItem;
    let rejectHide;
    const ui = setup(() => new Promise((_, reject) => { rejectHide = reject; }));
    ui.setDetailItem(() => new Promise(resolve => { resolveItem = resolve; }));
    ui.setSelected([{ dataset: { id: 'song-a' }, remove() {} }]);
    let button;
    const panel = {
        matches: selector => selector === '.selectionCommandsPanel',
        querySelectorAll: () => [],
        querySelector: selector => selector === '.psHideSelected' ? button : null,
        appendChild: child => { button = child; }
    };
    ui.addSelectionHideControl(panel);
    const pending = button.listeners.click();
    await Promise.resolve();
    assert.equal(button.attributes['aria-busy'], 'true');
    assert.equal(button.children[1].hidden, false);
    assert.match(button.children[2].textContent, /Preparing 1/);
    resolveItem({ Id: 'song-a', Type: 'Audio' });
    await new Promise(resolve => setImmediate(resolve));
    assert.match(button.children[2].textContent, /Hiding 1 of 1/);
    rejectHide({ status: 500 });
    await pending;
    assert.equal(button.disabled, false);
    assert.equal(button.attributes['aria-busy'], 'false');
    assert.equal(button.children[1].hidden, true);
    assert.equal(button.children[2].textContent, '');
    assert.match(ui.alerts[0], /1 item\(s\) could not/);
});

test('movie and series cards offer the dislike hide action', async () => {
    const requests = [];
    const ui = setup(async request => { requests.push(request.url); });
    for (const type of ['Movie', 'Series']) {
        let button;
        const item = {
            tagName: 'DIV', dataset: { id: type, type }, removed: false,
            querySelector(selector) { return selector === '.psHideVideo' ? button : null; },
            appendChild(child) { button = child; },
            remove() { this.removed = true; }
        };
        ui.addControls({ querySelectorAll: () => [item] });
        await click(button);
        assert.equal(item.removed, true);
    }
    assert.deepEqual(requests, ['ProgressSync/PersonalVideoVisibility/Movie', 'ProgressSync/PersonalVideoVisibility/Series']);
});

test('movie and series detail pages add a personal hide button without replacing sync controls', async () => {
    for (const type of ['Movie', 'Series']) {
        const requests = [];
        const ui = setup(async request => { requests.push(request); });
        ui.setDetailItem({ Id: 'video-1', Type: type });
        const buttons = [];
        const bar = {
            querySelector(selector) { return buttons.find(button => button.className.split(' ').includes(selector.slice(1))) || null; },
            insertBefore(button) { buttons.push(button); }
        };
        await ui.handleView({ querySelector: () => bar }, 'video-1');
        const hide = buttons.find(button => button.className.includes('psHideVideo'));
        assert.ok(hide, `missing ${type} hide button`);
        assert.ok(buttons.some(button => button.className === 'btnProgressSync'));
        await click(hide);
        assert.equal(requests[0].url, 'ProgressSync/PersonalVideoVisibility/video-1');
        assert.equal(hide.disabled, true);
        assert.equal(ui.skips, 0);
        assert.match(ui.alerts[0], /Hidden movies and series/);
    }
});

test('episode details do not offer the movie and series hide action', async () => {
    const ui = setup(async () => {});
    ui.setDetailItem({ Id: 'episode', Type: 'Episode' });
    const buttons = [];
    const bar = {
        querySelector() { return null; },
        insertBefore(button) { buttons.push(button); }
    };
    await ui.handleView({ querySelector: () => bar }, 'episode');
    assert.ok(!buttons.some(button => button.className.includes('psHideVideo')));
});

test('movie hide failures remain retryable and report the correct history tab', async () => {
    const ui = setup(async () => { throw { status: 500 }; });
    ui.setDetailItem({ Id: 'video-1', Type: 'Movie' });
    const buttons = [];
    const bar = {
        querySelector() { return null; },
        insertBefore(button) { buttons.push(button); }
    };
    await ui.handleView({ querySelector: () => bar }, 'video-1');
    const hide = buttons.find(button => button.className.includes('psHideVideo'));
    await click(hide);
    assert.equal(hide.disabled, false);
    assert.match(ui.alerts[0], /Hidden movies and series/);
});

test('full Now Playing page hides its current audio and skips its own player', async () => {
    const requests = [];
    const ui = setup(async request => { requests.push(request); });
    ui.setPagePlaying('page-song');
    ui.addControls({ querySelectorAll: () => [] });
    assert.equal(ui.pageButton.hidden, false);
    await click(ui.pageButton);
    assert.equal(requests[0].url, 'ProgressSync/PersonalMusicVisibility/page-song');
    assert.equal(ui.pageSkips, 1);
    assert.equal(ui.skips, 0);
    ui.runTimers();
    assert.equal(ui.pageStops, 1);
});

test('full player button follows track changes and is hidden for video or stopped playback', async () => {
    const requests = [];
    const ui = setup(async request => { requests.push(request); });
    const root = { querySelectorAll: () => [] };
    ui.setPagePlaying('first');
    ui.addControls(root);
    const button = ui.pageButton;
    ui.setPagePlaying('second');
    await click(button);
    assert.equal(requests[0].url, 'ProgressSync/PersonalMusicVisibility/second');
    ui.setPagePlaying('movie', 'Movie');
    ui.addControls(root);
    assert.equal(button.hidden, true);
    assert.equal(button.style.display, 'none');
    ui.setPagePlaying('third');
    ui.addControls(root);
    assert.equal(ui.pageButton, button);
    assert.equal(button.hidden, false);
    ui.setPagePlaying(null);
    ui.addControls(root);
    assert.equal(button.hidden, true);
});

test('adds hide controls to music listings and removes the hidden item', async () => {
    const ui = setup(async () => {});
    for (const type of ['Audio', 'MusicAlbum']) {
        let button;
        const item = {
            tagName: 'DIV', dataset: { id: 'song-a', type }, removed: false,
            querySelector(selector) { return selector === '.psHideMusic' ? button : null; },
            appendChild(child) { button = child; },
            remove() { this.removed = true; }
        };
        const root = { querySelectorAll: () => [item] };
        ui.addControls(root);
        assert.ok(button, `missing hide control for ${type}`);
        await click(button);
        assert.equal(item.removed, true);
    }
});

function click(button) {
    return button.listeners.click({ preventDefault() {}, stopPropagation() {} });
}

test('hiding the playing song saves the rule and skips it', async () => {
    const requests = [];
    const ui = setup(async request => { requests.push(request); });
    await click(ui.button);
    assert.equal(requests[0].url, 'ProgressSync/PersonalMusicVisibility/song-a');
    assert.equal(requests[0].type, 'POST');
    assert.equal(ui.skips, 1);
    ui.runTimers();
    assert.equal(ui.stops, 1);
});

test('does not stop playback after the skip advances to another song', async () => {
    const ui = setup(async () => {});
    await click(ui.button);
    ui.setPlaying('song-b');
    ui.runTimers();
    assert.equal(ui.stops, 0);
});

test('does not skip a different song if playback changes while hiding', async () => {
    let finish;
    const ui = setup(() => new Promise(resolve => { finish = resolve; }));
    const pending = click(ui.button);
    await Promise.resolve();
    ui.setPlaying('song-b');
    finish();
    await pending;
    assert.equal(ui.skips, 0);
});

test('reports hide failures without skipping playback', async () => {
    const ui = setup(async () => { throw { status: 500 }; });
    await click(ui.button);
    assert.equal(ui.skips, 0);
    assert.match(ui.alerts[0], /Could not confirm hiding/);
    assert.equal(ui.button.disabled, false);
});
