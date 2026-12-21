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

export default function (view) {
    LibraryMenu.setTabs('WatchHistory', 3, getTabs);

    view.addEventListener('viewshow', function () {
        LibraryMenu.setTabs('WatchHistory', 3, getTabs);
        loadDislikeSettings();
    });

    const buttons = view.querySelector('#psDislikeButtonsEnabled');
    const favoriteDislike = view.querySelector('#psFavoriteDislikeEnabled');
    const save = view.querySelector('#psSaveDislikeSettings');
    const status = view.querySelector('#psDislikeSettingsStatus');
    const form = view.querySelector('#psDislikeSettingsForm');

    if (form) {
        form.addEventListener('submit', async function (event) {
            event.preventDefault();
            save.disabled = true;
            status.textContent = 'Saving dislike settings…';
            try {
                const current = await ApiClient.getJSON(ApiClient.getUrl('ProgressSync/WatchHistoryMenu'));
                await ApiClient.ajax({
                    type: 'POST',
                    url: ApiClient.getUrl('ProgressSync/Admin/DislikeSettings'),
                    data: JSON.stringify({
                        Enabled: current.Enabled,
                        RatingsEnabled: current.RatingsEnabled,
                        DislikeButtonsEnabled: buttons.checked,
                        FavoriteDislikeEnabled: favoriteDislike.checked
                    }),
                    contentType: 'application/json'
                });
                window.dispatchEvent(new CustomEvent('progressSync:watchHistoryMenuChanged', {
                    detail: {
                        Enabled: current.Enabled,
                        DislikeButtonsEnabled: buttons.checked
                    }
                }));
                status.textContent = 'Dislike settings saved.';
            } catch (error) {
                status.textContent = 'Could not save dislike settings.';
                console.warn('[ProgressSync]', 'could not save dislike settings', error);
            } finally {
                save.disabled = false;
            }
        });
    }

    async function loadDislikeSettings() {
        if (!buttons || !favoriteDislike || !save) return;
        buttons.disabled = true;
        favoriteDislike.disabled = true;
        save.disabled = true;
        try {
            const settings = await ApiClient.getJSON(ApiClient.getUrl('ProgressSync/WatchHistoryMenu'));
            buttons.checked = settings.DislikeButtonsEnabled !== false;
            favoriteDislike.checked = settings.FavoriteDislikeEnabled === true;
            buttons.disabled = false;
            favoriteDislike.disabled = false;
            save.disabled = false;
            status.textContent = '';
        } catch (error) {
            status.textContent = 'Could not load dislike settings.';
            console.warn('[ProgressSync]', 'could not load dislike settings', error);
        }
    }
}
