const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const pages = path.join(__dirname, '../Jellyfin.Plugin.ProgressSync/Pages');
const source = fs.readFileSync(path.join(pages, 'PersonalVisibilityAutomation.js'), 'utf8');
const endpoint = 'ProgressSync/Admin/PersonalVisibilityAutomation';
const tick = () => new Promise(resolve => setImmediate(resolve));

function element(tag = '') {
    return {
        tag, children: [], listeners: {}, value: '', textContent: '', checked: false, disabled: false, selected: false,
        appendChild(child) {
            if (child.tag === 'fragment') {
                this.children.push(...child.children);
            } else {
                this.children.push(child);
            }
        },
        append(...children) { children.forEach(child => this.appendChild(child)); },
        replaceChildren(...children) { this.children = []; this.append(...children); },
        addEventListener(name, handler) { this.listeners[name] = handler; },
        querySelectorAll(selector) {
            return this.children.flatMap(child => [
                ...(selector === 'button' && child.tag === 'button' ? [child] : []),
                ...child.querySelectorAll(selector)
            ]);
        },
        get selectedOptions() { return this.children.filter(child => child.selected); }
    };
}

function setup(overrides = {}) {
    const elements = new Map();
    const page = { querySelector(selector) {
        if (!elements.has(selector)) elements.set(selector, element());
        return elements.get(selector);
    } };
    const view = { querySelector: () => page, addEventListener(name, handler) { this[name] = handler; } };
    const requests = [];
    const tabs = [];
    const result = {
        Users: [{ Id: 'a', Name: '<Alice>' }, { Id: 'b', Name: 'Bob' }],
        Settings: { ReviewEnabled: true, ReviewUserIds: ['a'], Threshold: 2, SyncEnabled: false, SourceUserIds: ['b'], TargetUserId: 'a' },
        ReviewItems: [{ ItemId: 'item/1', ItemName: '<Album>', ItemType: 'MusicAlbum', HideCount: 2 }]
    };
    const context = {
        document: { createElement: element, createDocumentFragment: () => element('fragment') },
        LibraryMenu: { setTabs: (...args) => tabs.push(args) },
        ApiClient: {
            getUrl: route => route,
            getJSON: overrides.getJSON || (async () => result),
            ajax: request => { requests.push(request); return overrides.ajax ? overrides.ajax(request) : Promise.resolve(); }
        },
        window: { confirm: overrides.confirm || (() => true) },
        console: { warn() {} }
    };
    vm.runInNewContext(source.replace('export default function (view)', 'globalThis.init = function (view)'), context);
    context.init(view);
    return { elements, view, requests, tabs };
}

test('loads settings safely and saves the selected users with a valid integer threshold', async () => {
    const { elements, view, requests, tabs } = setup();
    view.viewshow();
    await tick();
    assert.equal(tabs[0][1], 6);
    assert.equal(tabs[0][2]()[6].name, 'Hide automation');
    assert.equal(elements.get('#psHideReviewUsers').children[0].textContent, '<Alice>');
    assert.equal(elements.get('#psHideReviewItems').children[0].children[0].children[0].textContent, '<Album>');
    assert.equal(elements.get('#psHideAutomationFields').disabled, false);
    elements.get('#psHideTargetUser').value = 'a';
    const submit = elements.get('#psHideAutomationForm').listeners.submit;
    for (const value of ['1', '2.5', '', '9007199254740992']) {
        elements.get('#psHideThreshold').value = value;
        await submit({ preventDefault() {} });
        assert.match(elements.get('#psHideAutomationStatus').textContent, /whole-number/);
    }
    assert.equal(requests.length, 0);
    elements.get('#psHideThreshold').value = '3';
    await submit({ preventDefault() {} });
    assert.equal(requests[0].type, 'PUT');
    assert.equal(requests[0].url, endpoint);
    assert.equal(requests[0].contentType, 'application/json');
    assert.deepEqual(JSON.parse(requests[0].data), {
        ReviewEnabled: true, ReviewUserIds: ['a'], Threshold: 3, SyncEnabled: false, SourceUserIds: ['b'], TargetUserId: 'a'
    });
    assert.match(elements.get('#psHideAutomationStatus').textContent, /saved/);
});

test('requires confirmation for deletion, handles failure, and dismisses without reloading settings', async () => {
    let confirmed = false;
    const { elements, view, requests } = setup({
        confirm: () => confirmed,
        ajax: request => request.url.endsWith('/Delete') ? Promise.reject({ status: 403 }) : Promise.resolve()
    });
    view.viewshow();
    await tick();
    let card = elements.get('#psHideReviewItems').children[0];
    await card.children[1].listeners.click();
    assert.equal(requests.length, 0);
    confirmed = true;
    card.children[1].listeners.click();
    await tick();
    assert.equal(requests[0].url, endpoint + '/Review/item%2F1/Delete');
    assert.match(elements.get('#psHideReviewStatus').textContent, /HTTP 403/);
    assert.equal(card.children[1].disabled, false);
    elements.get('#psHideThreshold').value = '7';
    card.children[2].listeners.click();
    await tick();
    assert.equal(requests[1].type, 'POST');
    assert.equal(requests[1].url, endpoint + '/Review/item%2F1/Dismiss');
    assert.equal(elements.get('#psHideReviewItems').children.length, 0);
    assert.match(elements.get('#psHideReviewStatus').textContent, /dismissed.*No items/);
    assert.equal(elements.get('#psHideThreshold').value, '7');
});

test('syncs existing hides only when selected and reports retryable failures', async () => {
    let failSync = true;
    const { elements, view, requests } = setup({
        ajax: request => request.url.endsWith('/SyncExisting') && failSync
            ? Promise.reject({ status: 503 }) : Promise.resolve()
    });
    view.viewshow();
    await tick();
    const submit = elements.get('#psHideAutomationForm').listeners.submit;
    const choice = elements.get('#psHideSyncExisting');
    choice.checked = true;
    await submit({ preventDefault() {} });
    assert.equal(requests.length, 0);
    assert.match(elements.get('#psHideAutomationStatus').textContent, /Enable hide sync/);
    elements.get('#psHideSyncEnabled').checked = true;
    elements.get('#psHideTargetUser').value = 'a';
    await submit({ preventDefault() {} });
    assert.equal(requests[0].type, 'PUT');
    assert.equal(requests[1].url, endpoint + '/SyncExisting');
    assert.deepEqual(JSON.parse(requests[1].data), { SourceUserIds: ['b'], TargetUserId: 'a' });
    assert.match(elements.get('#psHideAutomationStatus').textContent, /Settings saved.*HTTP 503.*retry/);
    assert.equal(choice.checked, true);
    failSync = false;
    await submit({ preventDefault() {} });
    assert.equal(requests[3].url, endpoint + '/SyncExisting');
    assert.equal(choice.checked, false);
    assert.match(elements.get('#psHideAutomationStatus').textContent, /existing hides synced/);
    await submit({ preventDefault() {} });
    assert.equal(requests.length, 5);
    assert.equal(requests[4].type, 'PUT');
});

test('blocks duplicate mutations and reports load and save errors', async () => {
    let finish;
    const { elements, view, requests } = setup({ ajax: () => new Promise(resolve => { finish = resolve; }) });
    view.viewshow();
    await tick();
    const submit = elements.get('#psHideAutomationForm').listeners.submit;
    const first = submit({ preventDefault() {} });
    await submit({ preventDefault() {} });
    elements.get('#psHideReviewItems').children[0].children[2].listeners.click();
    assert.equal(requests.length, 1);
    assert.equal(elements.get('#psHideAutomationFields').disabled, true);
    finish();
    await first;
    assert.equal(elements.get('#psHideAutomationFields').disabled, false);

    const failed = setup({ getJSON: () => Promise.reject({ status: 503 }) });
    failed.view.viewshow();
    await tick();
    assert.equal(failed.elements.get('#psHideAutomationFields').disabled, true);
    assert.match(failed.elements.get('#psHideAutomationStatus').textContent, /HTTP 503/);

    const saveFailed = setup({ ajax: () => Promise.reject({ status: 500 }) });
    saveFailed.view.viewshow();
    await tick();
    await saveFailed.elements.get('#psHideAutomationForm').listeners.submit({ preventDefault() {} });
    assert.match(saveFailed.elements.get('#psHideAutomationStatus').textContent, /HTTP 500/);
    assert.equal(saveFailed.elements.get('#psHideAutomationFields').disabled, false);
});

test('loads the correct endpoint and sends a confirmed deletion only once', async () => {
    let finish;
    let prompt;
    const gets = [];
    const response = {
        Users: [],
        Settings: { ReviewEnabled: false, ReviewUserIds: [], Threshold: 2, SyncEnabled: false, SourceUserIds: [], TargetUserId: null },
        ReviewItems: [{ ItemId: 'album', ItemName: 'Album', ItemType: 'MusicAlbum', HideCount: 3 }]
    };
    const { elements, view, requests } = setup({
        getJSON: async url => { gets.push(url); return response; },
        confirm: message => { prompt = message; return true; },
        ajax: () => new Promise(resolve => { finish = resolve; })
    });
    view.viewshow();
    await tick();
    assert.deepEqual(gets, [endpoint]);
    const card = elements.get('#psHideReviewItems').children[0];
    card.children[1].listeners.click();
    card.children[1].listeners.click();
    card.children[2].listeners.click();
    assert.match(prompt, /Permanently delete.*Album.*tracks/);
    assert.equal(requests.length, 1);
    assert.equal(requests[0].url, endpoint + '/Review/album/Delete');
    finish();
    await tick();
    assert.match(elements.get('#psHideReviewStatus').textContent, /permanently deleted.*No items/);
});

test('all admin pages include the same hide automation tab at the correct index', () => {
    for (const [index, name] of ['WatchHistory', 'PlaybackLimits', 'Notifications', 'ProgressSync', 'MediaVisibility', 'Ratings', 'PersonalVisibilityAutomation'].entries()) {
        const code = fs.readFileSync(path.join(pages, name + '.js'), 'utf8');
        const context = {};
        vm.runInNewContext(code.replace('export default function (view)', 'globalThis.init = function (view)'), context);
        const tabs = context.getTabs();
        assert.equal(tabs.length, 7, name);
        assert.equal(tabs[index].href, 'configurationpage?name=' + name);
        assert.match(code, new RegExp("setTabs\\('WatchHistory', " + index + ', getTabs\\)'));
    }
});
