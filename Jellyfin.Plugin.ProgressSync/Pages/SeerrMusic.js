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
    const page = view.querySelector('#progressSyncSeerrMusic');
    const form = page.querySelector('#psSeerrMusicForm');
    const status = page.querySelector('#psSeerrMusicCredentialStatus');
    const saveStatus = page.querySelector('#psSeerrMusicSaveStatus');
    const saveButton = page.querySelector('#psSaveSeerrMusic');
    const testButton = page.querySelector('#psTestSeerrMusic');
    let isConfigured = false;

    LibraryMenu.setTabs('WatchHistory', 7, getTabs);

    view.addEventListener('viewshow', function () {
        LibraryMenu.setTabs('WatchHistory', 7, getTabs);
        loadSettings();
    });

    form.addEventListener('submit', saveSettings);
    testButton.addEventListener('click', testConnection);

    async function loadSettings() {
        status.textContent = 'Loading SeerrNG settings…';
        try {
            const settings = await ApiClient.getJSON(ApiClient.getUrl('ProgressSync/Admin/SeerrMusic'));
            isConfigured = settings.IsConfigured === true;
            page.querySelector('#psSeerrMusicServerUrl').value = settings.ServerUrl || '';
            testButton.disabled = !isConfigured;
            status.textContent = isConfigured
                ? 'SeerrNG is configured. The saved API key is hidden.'
                : 'SeerrNG is not configured.';
        } catch (error) {
            status.textContent = 'Could not load SeerrNG settings (' + errorText(error) + ').';
            console.warn('[ProgressSync]', 'could not load SeerrNG settings', error);
        }
    }

    async function saveSettings(event) {
        event.preventDefault();
        const update = {
            ServerUrl: page.querySelector('#psSeerrMusicServerUrl').value,
            ApiKey: page.querySelector('#psSeerrMusicApiKey').value,
            ClearCredentials: page.querySelector('#psSeerrMusicClearCredentials').checked
        };
        saveButton.disabled = true;
        testButton.disabled = true;
        saveStatus.textContent = 'Saving SeerrNG settings…';

        try {
            await ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('ProgressSync/Admin/SeerrMusic'),
                data: JSON.stringify(update),
                contentType: 'application/json'
            });
            page.querySelector('#psSeerrMusicApiKey').value = '';
            page.querySelector('#psSeerrMusicClearCredentials').checked = false;
            saveStatus.textContent = 'SeerrNG settings saved.';
            await loadSettings();
        } catch (error) {
            saveStatus.textContent = 'Could not save SeerrNG settings (' + errorText(error) + ').';
            console.warn('[ProgressSync]', 'could not save SeerrNG settings', error);
        } finally {
            saveButton.disabled = false;
            testButton.disabled = !isConfigured;
        }
    }

    async function testConnection() {
        testButton.disabled = true;
        saveStatus.textContent = 'Testing the SeerrNG connection…';
        try {
            const result = await ApiClient.ajax({
                type: 'POST',
                url: ApiClient.getUrl('ProgressSync/Admin/SeerrMusic/Test')
            });
            saveStatus.textContent = result && result.Message
                ? result.Message
                : 'Connected to SeerrNG.';
        } catch (error) {
            saveStatus.textContent = 'Could not connect to SeerrNG (' + errorText(error) + '). Check the URL and API key.';
            console.warn('[ProgressSync]', 'SeerrNG connection test failed', error);
        } finally {
            testButton.disabled = !isConfigured;
        }
    }
}
