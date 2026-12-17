using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.ProgressSync.Services;

/// <summary>
/// Calls SeerrNG's music search and request APIs using server-side credentials.
/// </summary>
public sealed class SeerrMusicService
{
    private readonly HttpClient _httpClient;
    private readonly SeerrMusicSettingsStore _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeerrMusicService"/> class.
    /// </summary>
    /// <param name="httpClient">The configured HTTP client.</param>
    /// <param name="settings">The connection settings.</param>
    public SeerrMusicService(HttpClient httpClient, SeerrMusicSettingsStore settings)
    {
        _httpClient = httpClient;
        _settings = settings;
    }

    /// <summary>Checks that the configured API key authenticates with SeerrNG.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The authenticated SeerrNG user response.</returns>
    public async Task<JsonElement> TestConnectionAsync(CancellationToken cancellationToken)
    {
        HttpRequestException? lastError = null;
        foreach (var endpoint in new[] { "user", "settings/main", "auth/me" })
        {
            try
            {
                return await SendJsonAsync(
                    HttpMethod.Get,
                    endpoint,
                    null,
                    cancellationToken,
                    false).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (
                ex.StatusCode is HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden
                    or HttpStatusCode.BadRequest
                    or HttpStatusCode.NotFound
                    or HttpStatusCode.MethodNotAllowed)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new HttpRequestException(
            "SeerrNG did not return a supported API endpoint.",
            null,
            HttpStatusCode.NotFound);
    }

    /// <summary>Searches SeerrNG music catalogs for artists, albums, and tracks.</summary>
    /// <param name="query">The search query.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The SeerrNG search results.</returns>
    public Task<JsonElement> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var encodedQuery = Uri.EscapeDataString(query);
        return GetJsonAsync($"music/search?q={encodedQuery}&limit=8", cancellationToken);
    }

    /// <summary>Gets an artist and its release groups from SeerrNG.</summary>
    /// <param name="musicBrainzId">The MusicBrainz artist ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The SeerrNG artist details.</returns>
    public Task<JsonElement> GetArtistAsync(string musicBrainzId, CancellationToken cancellationToken)
    {
        return GetJsonAsync($"artist/{Uri.EscapeDataString(musicBrainzId)}", cancellationToken);
    }

    /// <summary>Gets album details, including tracks when the SeerrNG API exposes them.</summary>
    /// <param name="musicBrainzId">The MusicBrainz release-group ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The album detail response.</returns>
    public async Task<JsonElement> GetAlbumAsync(string musicBrainzId, CancellationToken cancellationToken)
    {
        HttpRequestException? lastError = null;
        foreach (var endpoint in new[]
        {
            $"music/album/{Uri.EscapeDataString(musicBrainzId)}",
            $"music/release/{Uri.EscapeDataString(musicBrainzId)}",
            $"music/release-group/{Uri.EscapeDataString(musicBrainzId)}",
            $"album/{Uri.EscapeDataString(musicBrainzId)}"
        })
        {
            try
            {
                return await GetJsonAsync(endpoint, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (
                ex.StatusCode is HttpStatusCode.BadRequest
                    or HttpStatusCode.NotFound
                    or HttpStatusCode.MethodNotAllowed)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new HttpRequestException(
            "SeerrNG did not return a supported album endpoint.",
            null,
            HttpStatusCode.NotFound);
    }

    /// <summary>Requests an album as the SeerrNG account linked to a Jellyfin user.</summary>
    /// <param name="musicBrainzId">The MusicBrainz release-group ID.</param>
    /// <param name="jellyfinUserId">The authenticated Jellyfin user ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The created SeerrNG request.</returns>
    public async Task<JsonElement> RequestAlbumAsync(string musicBrainzId, Guid jellyfinUserId, CancellationToken cancellationToken)
    {
        var mappedUser = await GetJsonAsync(
            $"user/jellyfin/{jellyfinUserId:D}",
            cancellationToken).ConfigureAwait(false);
        if (!mappedUser.TryGetProperty("id", out var userIdValue)
            || userIdValue.ValueKind != JsonValueKind.Number
            || !userIdValue.TryGetInt32(out var seerrUserId)
            || seerrUserId <= 0)
        {
            throw new HttpRequestException(
                "SeerrNG did not return a valid linked user ID.",
                null,
                HttpStatusCode.BadGateway);
        }

        var body = JsonSerializer.Serialize(new
        {
            mediaType = "music",
            mediaId = musicBrainzId,
            userId = seerrUserId
        });
        return await SendJsonAsync(HttpMethod.Post, "request", body, cancellationToken).ConfigureAwait(false);
    }

    private Task<JsonElement> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        return SendJsonAsync(HttpMethod.Get, path, null, cancellationToken, true);
    }

    private async Task<JsonElement> SendJsonAsync(
        HttpMethod method,
        string path,
        string? body,
        CancellationToken cancellationToken,
        bool requireEnabled = true)
    {
        var settings = _settings.Current;
        if (!settings.IsConfigured)
        {
            throw new InvalidOperationException("Configure the SeerrNG URL and API key first.");
        }

        if (requireEnabled && !settings.Enabled)
        {
            throw new InvalidOperationException("The SeerrNG beta integration is disabled.");
        }

        var baseUri = new Uri(settings.ServerUrl!.TrimEnd('/') + "/api/v1/", UriKind.Absolute);
        using var request = new HttpRequestMessage(method, new Uri(baseUri, path));
        request.Headers.Add("X-Api-Key", settings.ApiKey!);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new HttpRequestException(
                "SeerrNG did not respond before the connection timeout.",
                ex,
                HttpStatusCode.BadGateway);
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException(
                $"Could not reach SeerrNG at {baseUri.Host}:{baseUri.Port}. Check the web address, port, and server network.",
                ex,
                HttpStatusCode.BadGateway);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                if (path.StartsWith("user/jellyfin/", StringComparison.Ordinal)
                    && response.StatusCode == HttpStatusCode.NotFound)
                {
                    throw new SeerrMusicUserNotLinkedException();
                }

                var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                detail = detail?.Trim();
                if (detail is { Length: > 300 })
                {
                    detail = detail[..300];
                }

                var message = $"SeerrNG returned HTTP {(int)response.StatusCode} ({response.StatusCode}).";
                if (!string.IsNullOrEmpty(detail))
                {
                    message += " " + detail;
                }

                throw new HttpRequestException(message, null, response.StatusCode);
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var document = await JsonDocument.ParseAsync(
                    stream,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return document.RootElement.Clone();
            }
        }
    }
}
