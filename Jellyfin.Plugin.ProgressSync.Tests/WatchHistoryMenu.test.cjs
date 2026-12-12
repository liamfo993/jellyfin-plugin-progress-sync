const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(
    path.join(__dirname, '../Jellyfin.Plugin.ProgressSync/Web/watchHistoryMenu.js'),
    'utf8'
);
const dashboardSource = fs.readFileSync(
    path.join(__dirname, '../Jellyfin.Plugin.ProgressSync/Pages/WatchHistory.js'),
    'utf8'
);

class Element {
    constructor(tagName = 'div') {
        this.tagName = tagName;
        this.children = [];
        this.dataset = {};
        this.style = {};
        this.attributes = {};
        this.listeners = {};
        this.classList = { add: (...names) => { this.className = [this.className, ...names].filter(Boolean).join(' '); } };
        this.isConnected = true;
        this.hidden = false;
        this.textContent = '';
        this.id = '';
    }

    addEventListener(name, callback) {
        this.listeners[name] = callback;
    }

    setAttribute(name, value) {
        this.attributes[name] = value;
    }

    getAttribute(name) {
        return this.attributes[name] ?? null;
    }

    append(...elements) {
        for (const element of elements) {
            this.appendChild(element);
        }
    }

    appendChild(element) {
        if (element.isFragment) {
            this.children.push(...element.children);
        } else {
            this.children.push(element);
        }
        return element;
    }

    replaceChildren(...elements) {
        this.children = [];
        this.append(...elements);
    }

    querySelector(selector) {
        return this.querySelectorAll(selector)[0] || null;
    }

    querySelectorAll(selector) {
        const matches = [];
        const className = selector.startsWith('.') ? selector.slice(1) : null;
        const id = selector.startsWith('#') ? selector.slice(1) : null;
        const visit = element => {
            if ((className && element.className?.split(' ').includes(className))
                || (id && element.id === id)) {
                matches.push(element);
            }
            element.children.forEach(visit);
        };
        this.children.forEach(visit);
        return matches;
    }
}

function fakeTimers() {
    let nextId = 0;
    const callbacks = new Map();
    return {
        setTimeout(callback) { const id = ++nextId; callbacks.set(id, callback); return id; },
        clearTimeout(id) { callbacks.delete(id); },
        run() { const pending = [...callbacks.values()]; callbacks.clear(); pending.forEach(callback => callback()); },
        count() { return callbacks.size; }
    };
}

function setup(compactLayout, getJSON, timers = fakeTimers(), userId = null, ajax = async () => {}) {
    const dialog = new Element();
    const dialogElements = new Map([
        ['.btnCancel', new Element('button')],
        ['.ps-wh-status', new Element('p')],
        ['.ps-wh-users', new Element('div')]
    ]);
    dialog.querySelector = selector => dialogElements.get(selector) || null;
    const options = [];
    let confirm = (_, __, callback) => callback(true);
    const context = {
        document: {
            createElement: tagName => new Element(tagName),
            createDocumentFragment() {
                const fragment = new Element();
                fragment.isFragment = true;
                return fragment;
            }
        },
        window: {
            matchMedia: () => ({ matches: compactLayout }),
            Dashboard: { confirm: (message, title, callback) => confirm(message, title, callback) }
        },
        console,
        Date,
        Intl,
        Map,
        Set,
        Promise,
        setTimeout: timers.setTimeout,
        clearTimeout: timers.clearTimeout
    };
    vm.runInNewContext(
        source.replace('export default function openWatchHistory', 'globalThis.openWatchHistory = function openWatchHistory'),
        context
    );

    const apiClient = {
        getUrl: route => route,
        getCurrentUserId: () => userId,
        ajax,
        async getJSON(route) {
            if (getJSON) {
                return getJSON(route);
            }
            if (route.endsWith('/RecentlyWatched/Users')) {
                return [{ Id: 'alice', Name: 'Alice' }];
            }
            return [];
        },
        getScaledImageUrl: id => 'image/' + id
    };
    context.window.ApiClient = apiClient;
    const dialogHelper = {
        createDialog(option) {
            options.push(option);
            dialog.innerHTML = '';
            return dialog;
        },
        open() {},
        close() {}
    };
    context.openWatchHistory(apiClient, dialogHelper);
    return { dialog, dialogElements, options, setConfirm(handler) { confirm = handler; } };
}

test('other users hidden music can be hidden for the viewer but not unhidden for the owner', async () => {
    const calls = [];
    const { dialogElements, setConfirm } = setup(false, route => {
        if (route.endsWith('/RecentlyWatched/Users')) return [{ Id: 'alice', Name: 'Alice' }, { Id: 'bob', Name: 'Bob' }];
        if (route.endsWith('/PersonalMusicVisibility')) return [{ Id: 'rule1', ItemId: 'song1', ArtworkItemId: 'album1', ItemName: 'Hidden song', ItemType: 'Audio' }];
        if (route.endsWith('/PersonalVisibility/Users/bob')) return [
            { Id: 'rule2', ItemId: 'song2', ItemName: 'Bob song', ItemType: 'Audio' },
            { Id: 'rule3', ItemId: 'song3', ItemName: 'Shared hide', ItemType: 'Audio', IsHiddenForViewer: true }
        ];
        return [];
    }, fakeTimers(), 'alice', async request => { calls.push(request); });
    await new Promise(resolve => setImmediate(resolve));
    const [alice, bob] = dialogElements.get('.ps-wh-users').children;
    alice.open = true;
    alice.listeners.toggle();
    bob.open = true;
    bob.listeners.toggle();
    await new Promise(resolve => setImmediate(resolve));
    const aliceContent = alice.children[1];
    const aliceTabs = aliceContent.children[1].children;
    const hiddenTab = aliceTabs.find(tab => tab.textContent === 'Hidden music (1)');
    assert.ok(hiddenTab);
    assert.ok(bob.children[1].children[1].children.some(tab => tab.textContent === 'Hidden music (2)'));
    const bobGrid = bob.children[1].children[7];
    const bobDetails = bobGrid.children[0].children[1];
    assert.equal(bobGrid.children[1].children[1].children[2].textContent, 'Hidden for you');
    assert.equal(bobDetails.children[0].textContent, 'Bob song');
    assert.equal(bobDetails.children[2].textContent, 'Hide for me');
    setConfirm((_, __, callback) => callback(false));
    await bobDetails.children[2].listeners.click();
    assert.equal(calls.length, 0);
    assert.equal(bobDetails.children[2].disabled, false);
    setConfirm((_, __, callback) => callback(true));
    await bobDetails.children[2].listeners.click();
    assert.equal(calls[0].type, 'POST');
    assert.equal(calls[0].url, 'ProgressSync/PersonalMusicVisibility/song2');
    assert.equal(bobGrid.children[0].children[1].children[2].textContent, 'Hidden for you');
    hiddenTab.listeners.click();
    const hiddenGrid = aliceContent.children[7];
    const [artwork, details] = hiddenGrid.children[1].children;
    assert.equal(artwork.children[0].src, 'image/song1');
    assert.equal(details.children[0].textContent, 'Hidden song');
    artwork.children[0].listeners.error();
    assert.equal(artwork.children[0].src, 'image/album1');
    artwork.children[0].listeners.error();
    assert.equal(artwork.children[0].textContent, 'music_note');
    await details.children[2].listeners.click();
    assert.equal(calls[1].type, 'DELETE');
    assert.equal(calls[1].url, 'ProgressSync/PersonalMusicVisibility/rule1');
    assert.equal(hiddenGrid.children[0].textContent, 'No personally hidden songs or albums.');
});

test('hiding another user’s item shows progress and clears it on failure', async () => {
    let rejectHide;
    const { dialogElements } = setup(false, route => {
        if (route.endsWith('/RecentlyWatched/Users')) return [{ Id: 'bob', Name: 'Bob' }];
        if (route.endsWith('/PersonalVisibility/Users/bob')) {
            return [{ Id: 'rule', ItemId: 'song', ItemName: 'Song', ItemType: 'Audio' }];
        }
        return [];
    }, fakeTimers(), 'alice', () => new Promise((_, reject) => { rejectHide = reject; }));
    await new Promise(resolve => setImmediate(resolve));
    const bob = dialogElements.get('.ps-wh-users').children[0];
    bob.open = true;
    bob.listeners.toggle();
    await new Promise(resolve => setImmediate(resolve));
    const details = bob.children[1].children[7].children[0].children[1];
    const [button, message] = details.children.slice(2);
    const pending = button.listeners.click();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(button.disabled, true);
    assert.equal(button.getAttribute('aria-busy'), 'true');
    assert.equal(message.textContent, 'Hiding…');
    rejectHide({ status: 500 });
    await pending;
    assert.equal(button.disabled, false);
    assert.equal(button.getAttribute('aria-busy'), 'false');
    assert.match(message.textContent, /Could not confirm hiding/);
});

test('hidden movies and series show artwork and unhide only the selected rule', async () => {
    const calls = [];
    const { dialogElements } = setup(false, route => {
        if (route.endsWith('/RecentlyWatched/Users')) return [{ Id: 'alice', Name: 'Alice' }, { Id: 'bob', Name: 'Bob' }];
        if (route.endsWith('/PersonalVideoVisibility')) return [
            { Id: 'movie-rule', ItemId: 'movie1', ItemName: 'Hidden movie', ItemType: 'Movie' },
            { Id: 'series-rule', ItemId: 'series1', ItemName: 'Hidden series', ItemType: 'Series' }
        ];
        return [];
    }, fakeTimers(), 'alice', async request => { calls.push(request); });
    await new Promise(resolve => setImmediate(resolve));
    const [alice, bob] = dialogElements.get('.ps-wh-users').children;
    alice.open = true;
    alice.listeners.toggle();
    bob.open = true;
    bob.listeners.toggle();
    await new Promise(resolve => setImmediate(resolve));
    const content = alice.children[1];
    const tabs = content.children[1].children;
    const tab = tabs.find(item => item.textContent === 'Hidden movies and series (2)');
    assert.ok(tab);
    assert.ok(bob.children[1].children[1].children.some(item => item.textContent === 'Hidden movies and series (0)'));
    tab.listeners.click();
    const grid = content.children[8];
    const [movieArt, movieDetails] = grid.children[1].children;
    const [seriesArt, seriesDetails] = grid.children[2].children;
    assert.equal(movieArt.children[0].src, 'image/movie1');
    assert.equal(seriesArt.children[0].src, 'image/series1');
    assert.equal(seriesDetails.children[0].textContent, 'Hidden series');
    seriesArt.children[0].listeners.error();
    assert.equal(seriesArt.children[0].textContent, 'tv');
    const unhide = movieDetails.children[2];
    const pending = unhide.listeners.click();
    assert.equal(unhide.disabled, true);
    assert.equal(unhide.getAttribute('aria-busy'), 'true');
    await pending;
    assert.equal(calls[0].url, 'ProgressSync/PersonalVideoVisibility/movie-rule');
    assert.equal(grid.children.length, 2);
    assert.equal(grid.children[1].children[1].children[0].textContent, 'Hidden series');
    assert.equal(tab.textContent, 'Hidden movies and series (1)');
});

test('selected hidden items are unhidden with progress and failures stay selectable', async () => {
    const calls = [];
    const { dialogElements } = setup(false, route => {
        if (route.endsWith('/RecentlyWatched/Users')) return [{ Id: 'alice', Name: 'Alice' }];
        if (route.endsWith('/PersonalVideoVisibility')) return [
            { Id: 'a', ItemId: 'm1', ItemName: 'A', ItemType: 'Movie' },
            { Id: 'b', ItemId: 'm2', ItemName: 'B', ItemType: 'Movie' },
            { Id: 'c', ItemId: 'm3', ItemName: 'C', ItemType: 'Movie' }
        ];
        return [];
    }, fakeTimers(), 'alice', async request => {
        calls.push(request);
        if (request.url.endsWith('/b')) throw { status: 500 };
    });
    await new Promise(resolve => setImmediate(resolve));
    const alice = dialogElements.get('.ps-wh-users').children[0];
    alice.open = true;
    alice.listeners.toggle();
    await new Promise(resolve => setImmediate(resolve));
    const grid = alice.children[1].children[8];
    const [, unhide] = grid.children[0].children;
    assert.equal(unhide.textContent, 'Unhide selected (0)');
    assert.equal(unhide.disabled, true);
    const checkbox = index => grid.children[index].children[1].children[4].children[0];
    checkbox(1).checked = true;
    checkbox(1).listeners.change();
    checkbox(2).checked = true;
    checkbox(2).listeners.change();
    assert.equal(unhide.textContent, 'Unhide selected (2)');
    await unhide.listeners.click();
    assert.deepEqual(calls.map(call => call.url), [
        'ProgressSync/PersonalVideoVisibility/a', 'ProgressSync/PersonalVideoVisibility/b']);
    assert.equal(grid.children.length, 3);
    assert.equal(grid.children[1].children[1].children[0].textContent, 'B');
    assert.equal(grid.children[2].children[1].children[0].textContent, 'C');
    assert.match(grid.children[0].children[2].textContent, /Could not unhide 1 item/);
    assert.equal(grid.children[0].children[1].textContent, 'Unhide selected (0)');
});

test('uses a fullscreen dialog on compact layouts', () => {
    const { options } = setup(true);
    assert.equal(options[0].size, 'fullscreen');
    assert.equal(setup(false).options[0].size, 'small');
});

test('compact dialog styles remove desktop size limits', () => {
    const { dialog } = setup(true);
    const compactRule = dialog.innerHTML.match(/@media\(max-width:80em\),\(max-height:45em\)\{\.ps-watch-history-dialog\{([^}]*)\}\}/);
    assert.ok(compactRule);
    for (const declaration of [
        'top:0!important', 'right:0!important', 'bottom:0!important', 'left:0!important',
        'width:auto!important', 'height:auto!important', 'max-width:none!important', 'max-height:none!important'
    ]) {
        assert.ok(compactRule[1].includes(declaration), `Missing ${declaration}`);
    }
});

test('history tabs switch panels and hidden panels have an explicit display rule', async () => {
    const { dialog, dialogElements } = setup(false);
    await new Promise(resolve => setImmediate(resolve));
    const card = dialogElements.get('.ps-wh-users').children[0];
    card.open = true;
    card.listeners.toggle();
    await new Promise(resolve => setImmediate(resolve));

    const content = card.children[1];
    const tabs = content.children[1].children;
    const grids = content.children.slice(2);
    assert.equal(tabs[0].hidden, true);
    assert.equal(grids[1].hidden, false);
    assert.equal(grids[2].hidden, true);

    tabs[2].listeners.click();
    assert.equal(grids[1].hidden, true);
    assert.equal(grids[2].hidden, false);

    assert.match(source, /\.ps-watch-history-dialog \[hidden\]\{display:none!important\}/);
    assert.match(dashboardSource, /viewConfig\.key === selectedView\.key/);
});

test('watched tabs render without waiting for in-progress history', async () => {
    let finishInProgress;
    const pending = new Promise(resolve => { finishInProgress = resolve; });
    const { dialogElements } = setup(false, route => {
        if (route.endsWith('/RecentlyWatched/Users')) {
            return [{ Id: 'alice', Name: 'Alice' }];
        }
        return route.includes('/InProgress/') ? pending : [];
    });
    await new Promise(resolve => setImmediate(resolve));
    const card = dialogElements.get('.ps-wh-users').children[0];
    card.open = true;
    card.listeners.toggle();
    await new Promise(resolve => setImmediate(resolve));
    const content = card.children[1];
    assert.equal(content.children[3].children[0].textContent, 'No recent movies.');
    assert.equal(content.children[5].children[0].textContent, 'Loading…');
    finishInProgress([]);
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(content.children[5].children[0].textContent, 'No in-progress movies.');
});

function setupDashboard(getJSON, timers = fakeTimers()) {
    const elements = new Map([
        '#psHistoryUsers', '#psHistoryStatus', '#psHistoryUserCount', '#psShowWatchHistoryMenu',
        '#psWatchHistoryMenuStatus', '#psSaveWatchHistoryMenu', '#psVisibilityUsers',
        '#psVisibilityStatus', '#psSaveVisibility', '#psRefreshHistory'
    ].map(id => [id, new Element()]));
    const page = { querySelector: id => elements.get(id) };
    const view = new Element();
    view.querySelector = () => page;
    const context = {
        document: {
            createElement: tagName => new Element(tagName),
            createDocumentFragment() {
                const fragment = new Element();
                fragment.isFragment = true;
                return fragment;
            }
        },
        LibraryMenu: { setTabs() {} },
        ApiClient: {
            getUrl: route => route,
            getJSON,
            getScaledImageUrl: () => ''
        },
        console,
        Date,
        Intl,
        Map,
        Set,
        Promise,
        setTimeout: timers.setTimeout,
        clearTimeout: timers.clearTimeout
    };
    vm.runInNewContext(dashboardSource.replace('export default function (view)', 'globalThis.init = function (view)'), context);
    context.init(view);
    view.listeners.viewshow();
    return { view, elements };
}

function dashboardResponse(route) {
    if (route.endsWith('/RecentlyWatched/Users')) return [{ Id: 'alice', Name: 'Alice' }];
    if (route.endsWith('/WatchHistoryVisibility')) return { Users: [], Rules: [] };
    if (route.endsWith('/WatchHistoryMenu')) return { Enabled: false };
    return [];
}

test('dashboard renders watched history before in-progress completes', async () => {
    let finishInProgress;
    const pending = new Promise(resolve => { finishInProgress = resolve; });
    const { elements } = setupDashboard(route => route.includes('/InProgress/') ? pending : dashboardResponse(route));
    await new Promise(resolve => setImmediate(resolve));
    const card = elements.get('#psHistoryUsers').children[0];
    card.open = true;
    card.listeners.toggle();
    await new Promise(resolve => setImmediate(resolve));
    const content = card.children[1];
    assert.equal(content.children[3].children[0].textContent, 'No recent movies.');
    assert.equal(content.children[5].children[0].textContent, 'Loading…');
    finishInProgress([]);
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(content.children[5].children[0].textContent, 'No in-progress movies.');
});

test('menu updates the first tab as playback starts and stops and cancels polling on collapse', async () => {
    const timers = fakeTimers();
    let current = [];
    const { dialogElements } = setup(false, route => {
        if (route.endsWith('/RecentlyWatched/Users')) return [{ Id: 'alice', Name: 'Alice' }];
        if (route.includes('/CurrentlyWatching/')) return current;
        return [];
    }, timers);
    await new Promise(resolve => setImmediate(resolve));
    const card = dialogElements.get('.ps-wh-users').children[0];
    card.open = true;
    card.listeners.toggle();
    await new Promise(resolve => setImmediate(resolve));
    const content = card.children[1];
    const tabs = content.children[1].children;
    assert.equal(tabs[0].hidden, true);
    current = [{ ItemId: 'film', ItemName: 'Film', ItemType: 'Movie', CurrentlyWatching: true, ProgressPercent: 50 }];
    timers.run();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(tabs[0].hidden, false);
    assert.equal(tabs[0].textContent, 'Currently watching (1)');
    assert.equal(content.children[2].hidden, false);
    current = [];
    timers.run();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(tabs[0].hidden, true);
    assert.equal(content.children[3].hidden, false);
    card.open = false;
    card.listeners.toggle();
    assert.equal(timers.count(), 0);
});

test('dashboard updates active playback, respects tab selection, and skips hidden tabs in keyboard navigation', async () => {
    const timers = fakeTimers();
    let current = [
        { ItemId: 'film', ItemName: 'Film', ItemType: 'Movie', CurrentlyWatching: true },
        { ItemId: 'episode', ItemName: 'Episode', ItemType: 'Episode', CurrentlyWatching: true }
    ];
    const { view, elements } = setupDashboard(
        route => route.includes('/CurrentlyWatching/') ? current : dashboardResponse(route),
        timers);
    await new Promise(resolve => setImmediate(resolve));
    const card = elements.get('#psHistoryUsers').children[0];
    card.open = true;
    card.listeners.toggle();
    await new Promise(resolve => setImmediate(resolve));
    const content = card.children[1];
    const tabList = content.children[1];
    const tabs = tabList.children;
    assert.equal(tabs[0].hidden, false);
    assert.equal(tabs[0].textContent, 'Currently watching (2)');
    assert.equal(content.children[2].children.length, 2);
    tabs[2].listeners.click();
    timers.run();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(tabs[2].getAttribute('aria-selected'), 'true');
    current = [];
    timers.run();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(tabs[0].hidden, true);
    tabs[1].focus = () => {};
    tabList.listeners.keydown({ key: 'ArrowRight', target: tabs[4], preventDefault() {} });
    assert.equal(tabs[1].getAttribute('aria-selected'), 'true');
    view.listeners.viewhide();
    timers.run();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(timers.count(), 0);
});

test('menu reports playback errors and ignores responses from a closed card', async () => {
    const timers = fakeTimers();
    let response = () => Promise.reject({ status: 503 });
    const { dialogElements } = setup(false, route => {
        if (route.endsWith('/RecentlyWatched/Users')) return [{ Id: 'alice', Name: 'Alice' }];
        return route.includes('/CurrentlyWatching/') ? response() : [];
    }, timers);
    await new Promise(resolve => setImmediate(resolve));
    const card = dialogElements.get('.ps-wh-users').children[0];
    card.open = true;
    card.listeners.toggle();
    await new Promise(resolve => setImmediate(resolve));
    const content = card.children[1];
    const status = content.children.at(-1);
    assert.equal(status.hidden, false);
    assert.match(status.textContent, /HTTP 503/);
    let finish;
    const pending = new Promise(resolve => { finish = resolve; });
    response = () => pending;
    timers.run();
    card.open = false;
    card.listeners.toggle();
    finish([{ ItemId: 'film', ItemName: 'Film', ItemType: 'Movie' }]);
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(content.children[1].children[0].hidden, true);
    assert.equal(timers.count(), 0);
});
