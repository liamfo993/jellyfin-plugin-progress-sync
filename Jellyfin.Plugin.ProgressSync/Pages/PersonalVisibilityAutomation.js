function configurationPageUrl(name) {
    return 'configurationpage?name=' + encodeURIComponent(name);
}

function getTabs() {
    return [
        { href: configurationPageUrl('WatchHistory'), name: 'Watch history' },
        { href: configurationPageUrl('PlaybackLimits'), name: 'Playback limits' },
        { href: configurationPageUrl('Notifications'), name: 'Notifications' },
        { href: configurationPageUrl('ProgressSync'), name: 'Progress sync' },
        { href: configurationPageUrl('MediaVisibility'), name: 'Media visibility' },
        { href: configurationPageUrl('Ratings'), name: 'Ratings' },
        { href: configurationPageUrl('PersonalVisibilityAutomation'), name: 'Hide automation' },
        { href: configurationPageUrl('SeerrMusic'), name: 'Seerr music' }
    ];
}

function errorText(error) {
    return error && typeof error.status === 'number' ? 'HTTP ' + error.status : 'network error';
}

export default function (view) {
    const page = view.querySelector('#progressSyncHideAutomation');
    const fields = page.querySelector('#psHideAutomationFields');
    const status = page.querySelector('#psHideAutomationStatus');
    const reviewStatus = page.querySelector('#psHideReviewStatus');
    const reviewItems = page.querySelector('#psHideReviewItems');
    const reviewUsers = page.querySelector('#psHideReviewUsers');
    const sourceUsers = page.querySelector('#psHideSourceUsers');
    const targetUser = page.querySelector('#psHideTargetUser');
    const reviewEnabled = page.querySelector('#psHideReviewEnabled');
    const syncEnabled = page.querySelector('#psHideSyncEnabled');
    const syncExisting = page.querySelector('#psHideSyncExisting');
    const threshold = page.querySelector('#psHideThreshold');
    const endpoint = 'ProgressSync/Admin/PersonalVisibilityAutomation';
    let loaded = false;
    let busy = false;
    let items = [];

    LibraryMenu.setTabs('WatchHistory', 6, getTabs);
    view.addEventListener('viewshow', function () {
        LibraryMenu.setTabs('WatchHistory', 6, getTabs);
        loadSettings();
    });
    page.querySelector('#psHideAutomationForm').addEventListener('submit', saveSettings);

    function setBusy(value) {
        busy = value;
        fields.disabled = value || !loaded;
        reviewItems.querySelectorAll('button').forEach(function (button) {
            button.disabled = value;
        });
    }

    async function loadSettings() {
        if (busy) {
            return;
        }

        loaded = false;
        setBusy(true);
        status.textContent = 'Loading hide automation settings…';
        reviewStatus.textContent = 'Loading review items…';
        reviewItems.replaceChildren();
        try {
            const result = await ApiClient.getJSON(ApiClient.getUrl(endpoint));
            const settings = result.Settings;
            renderUsers(reviewUsers, result.Users, settings.ReviewUserIds, false);
            renderUsers(sourceUsers, result.Users, settings.SourceUserIds, false);
            renderUsers(targetUser, result.Users, settings.TargetUserId ? [settings.TargetUserId] : [], true);
            reviewEnabled.checked = settings.ReviewEnabled;
            syncEnabled.checked = settings.SyncEnabled;
            syncExisting.checked = false;
            threshold.value = settings.Threshold;
            items = result.ReviewItems.slice();
            renderReviewItems();
            loaded = true;
            status.textContent = '';
        } catch (error) {
            status.textContent = 'Could not load hide automation settings (' + errorText(error) + '). Reopen this tab to retry.';
            reviewStatus.textContent = 'Review items could not be loaded.';
            console.warn('[ProgressSync]', 'could not load hide automation', error);
        } finally {
            setBusy(false);
        }
    }

    function renderUsers(select, users, selectedIds, includeEmpty) {
        const fragment = document.createDocumentFragment();
        if (includeEmpty) {
            const empty = document.createElement('option');
            empty.value = '';
            empty.textContent = 'Select a target user';
            fragment.appendChild(empty);
        }

        users.forEach(function (user) {
            const option = document.createElement('option');
            option.value = user.Id;
            option.textContent = user.Name;
            option.selected = (selectedIds || []).includes(user.Id);
            fragment.appendChild(option);
        });
        select.replaceChildren(fragment);
    }

    async function saveSettings(event) {
        event.preventDefault();
        if (busy || !loaded) {
            return;
        }

        const value = Number(threshold.value);
        if (!threshold.value || !Number.isSafeInteger(value) || value < 2) {
            status.textContent = 'Enter a whole-number threshold of at least 2.';
            return;
        }

        if (syncExisting.checked && !syncEnabled.checked) {
            status.textContent = 'Enable hide sync to copy existing hides.';
            return;
        }

        const settings = {
            ReviewEnabled: reviewEnabled.checked,
            ReviewUserIds: Array.from(reviewUsers.selectedOptions, option => option.value),
            Threshold: value,
            SyncEnabled: syncEnabled.checked,
            SourceUserIds: Array.from(sourceUsers.selectedOptions, option => option.value),
            TargetUserId: targetUser.value || null
        };
        setBusy(true);
        status.textContent = 'Saving hide automation settings…';
        let settingsSaved = false;
        try {
            await ApiClient.ajax({
                type: 'PUT',
                url: ApiClient.getUrl(endpoint),
                data: JSON.stringify(settings),
                contentType: 'application/json'
            });
            settingsSaved = true;
            if (syncExisting.checked) {
                status.textContent = 'Syncing existing hides…';
                await ApiClient.ajax({
                    type: 'POST',
                    url: ApiClient.getUrl(endpoint + '/SyncExisting'),
                    data: JSON.stringify({ SourceUserIds: settings.SourceUserIds, TargetUserId: settings.TargetUserId }),
                    contentType: 'application/json'
                });
                syncExisting.checked = false;
                status.textContent = 'Hide automation settings saved and existing hides synced.';
            } else {
                status.textContent = 'Hide automation settings saved.';
            }
        } catch (error) {
            status.textContent = settingsSaved
                ? (error && error.status === 409
                    ? 'Sync settings changed. Reopen this tab and try again.'
                    : 'Settings saved, but existing hides could not be synced (' + errorText(error) + '). Save again to retry.')
                : 'Could not save hide automation settings (' + errorText(error) + ').';
            console.warn('[ProgressSync]', 'could not save hide automation', error);
        } finally {
            setBusy(false);
        }
    }

    function renderReviewItems() {
        const fragment = document.createDocumentFragment();
        items.forEach(function (item) {
            const card = document.createElement('div');
            card.className = 'ps-review-item';
            const details = document.createElement('div');
            details.className = 'ps-review-details';
            const name = document.createElement('strong');
            name.textContent = item.ItemName;
            const description = document.createElement('div');
            description.className = 'fieldDescription';
            description.textContent = item.ItemType + ' · ' + item.HideCount + ' hide' + (item.HideCount === 1 ? '' : 's') + ' when queued';
            details.append(name, description);
            const remove = document.createElement('button');
            remove.type = 'button';
            remove.className = 'emby-button raised';
            remove.textContent = 'Delete permanently';
            remove.addEventListener('click', function () {
                reviewAction(item, 'Delete');
            });
            const dismiss = document.createElement('button');
            dismiss.type = 'button';
            dismiss.className = 'emby-button raised';
            dismiss.textContent = 'Dismiss';
            dismiss.addEventListener('click', function () {
                reviewAction(item, 'Dismiss');
            });
            card.append(details, remove, dismiss);
            fragment.appendChild(card);
        });
        reviewItems.replaceChildren(fragment);
        reviewStatus.textContent = items.length
            ? items.length + ' item' + (items.length === 1 ? '' : 's') + ' awaiting review.'
            : 'No items awaiting review.';
    }

    async function reviewAction(item, action) {
        if (busy || !loaded) {
            return;
        }

        if (action === 'Delete' && !window.confirm('Permanently delete "' + item.ItemName + '"? Deleting an album also deletes its tracks. This cannot be undone.')) {
            return;
        }

        setBusy(true);
        reviewStatus.textContent = action === 'Delete' ? 'Deleting item…' : 'Dismissing item…';
        try {
            await ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl(endpoint + '/Review/' + encodeURIComponent(item.ItemId) + '/' + action)
            });
            items = items.filter(candidate => candidate.ItemId !== item.ItemId);
            renderReviewItems();
            reviewStatus.textContent = (action === 'Delete' ? 'Item permanently deleted. ' : 'Item dismissed. ') + reviewStatus.textContent;
        } catch (error) {
            reviewStatus.textContent = 'Could not ' + (action === 'Delete' ? 'delete' : 'dismiss') + ' item (' + errorText(error) + ').';
            console.warn('[ProgressSync]', 'could not ' + action.toLowerCase() + ' review item', error);
        } finally {
            setBusy(false);
        }
    }
}
