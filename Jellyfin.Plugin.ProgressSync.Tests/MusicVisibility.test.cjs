const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../Jellyfin.Plugin.ProgressSync/Web/progressSync.js'), 'utf8');

function setup(ajax) {
    let playingId = 'song-a';
    let skips = 0;
    let stops = 0;
    const timers = [];
    const alerts = [];
    const next = { click() { skips++; } };
    const bar = {
        querySelector(selector) {
            if (selector.includes('data-itemtype')) return playingId ? { dataset: { id: playingId } } : null;
            if (selector === '.nextTrackButton') return next;
            if (selector === '.stopButton') return { click() { stops++; } };
            return null;
        }
    };
    const document = {
        body: {},
        addEventListener() {},
        getElementById() { return null; },
        querySelector(selector) { return selector === '.nowPlayingBar:not(.hide)' ? bar : null; },
        querySelectorAll() { return []; },
        createElement() {
            return {
                children: [], listeners: {}, dataset: {},
                setAttribute() {},
                appendChild(child) { this.children.push(child); },
                addEventListener(event, handler) { this.listeners[event] = handler; }
            };
        }
    };
    const apiClient = {
        getCurrentUserId: () => 'user',
        getUrl: route => route,
        getJSON: async () => ({ Enabled: false }),
        ajax
    };
    const window = { ApiClient: apiClient, Dashboard: { alert: text => alerts.push(text) }, addEventListener() {} };
    vm.runInNewContext(source.replace('})();', 'window.testMusicHideButton = musicHideButton; window.testAddMusicControls = addMusicControls;\n})();'), {
        window, document, console, URLSearchParams, MutationObserver: class { observe() {} },
        queueMicrotask() {}, requestAnimationFrame() {}, setTimeout(callback) { timers.push(callback); }
    });
    return {
        button: window.testMusicHideButton(() => 'song-a'),
        addControls: window.testAddMusicControls,
        setPlaying(id) { playingId = id; },
        get skips() { return skips; },
        get stops() { return stops; },
        runTimers() { timers.splice(0).forEach(callback => callback()); },
        alerts
    };
}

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
