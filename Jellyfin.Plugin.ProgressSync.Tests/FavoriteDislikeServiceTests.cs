using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.ProgressSync.Models;
using Jellyfin.Plugin.ProgressSync.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.ProgressSync.Tests;

public sealed class FavoriteDislikeServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "ps-favorite-dislike-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FavoriteHidesTrackAndUnfavoriteRemovesOnlyFavoriteDislike()
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song" };
        var settings = new WatchHistoryMenuStore(
            Path.Combine(_directory, "settings.json"),
            NullLogger<WatchHistoryMenuStore>.Instance);
        settings.SetFavoriteDislikeEnabled(true);
        var rules = new MediaVisibilityStore(
            Path.Combine(_directory, "rules.json"),
            NullLogger<MediaVisibilityStore>.Instance);
        var visibility = new MediaVisibilityService(
            server.Library.Object,
            server.Users.Object,
            rules,
            NullLogger<MediaVisibilityService>.Instance);
        var service = new FavoriteDislikeService(
            server.UserData.Object,
            settings,
            rules,
            visibility,
            NullLogger<FavoriteDislikeService>.Instance);

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = song,
            UserData = new UserItemData { Key = "key", IsFavorite = true },
            SaveReason = UserDataSaveReason.UpdateUserRating,
            Keys = []
        });

        var favoriteRule = Assert.Single(rules.Rules);
        Assert.True(favoriteRule.IsFavoriteDislike);
        Assert.Equal("Audio", favoriteRule.PersonalItemType);

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = song,
            UserData = new UserItemData { Key = "key", IsFavorite = false },
            SaveReason = UserDataSaveReason.UpdateUserRating,
            Keys = []
        });

        Assert.Empty(rules.Rules);
    }

    [Fact]
    public async Task FavoritingAlbumHidesAlbumAndUnfavoritingRemovesIt()
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var album = new MusicAlbum { Id = Guid.NewGuid(), Name = "Album" };
        var settings = new WatchHistoryMenuStore(
            Path.Combine(_directory, "settings.json"),
            NullLogger<WatchHistoryMenuStore>.Instance);
        settings.SetFavoriteDislikeEnabled(true);
        var rules = new MediaVisibilityStore(
            Path.Combine(_directory, "rules.json"),
            NullLogger<MediaVisibilityStore>.Instance);
        var visibility = new MediaVisibilityService(
            server.Library.Object,
            server.Users.Object,
            rules,
            NullLogger<MediaVisibilityService>.Instance);
        var service = new FavoriteDislikeService(
            server.UserData.Object,
            settings,
            rules,
            visibility,
            NullLogger<FavoriteDislikeService>.Instance);

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = album,
            UserData = new UserItemData { Key = "key", IsFavorite = true },
            SaveReason = UserDataSaveReason.UpdateUserRating,
            Keys = []
        });

        var rule = Assert.Single(rules.Rules);
        Assert.True(rule.IsFavoriteDislike);
        Assert.Equal("MusicAlbum", rule.PersonalItemType);

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = album,
            UserData = new UserItemData { Key = "key", IsFavorite = false },
            SaveReason = UserDataSaveReason.UpdateUserRating,
            Keys = []
        });

        Assert.Empty(rules.Rules);
    }

    [Fact]
    public async Task UnfavoritingDoesNotRemoveManualHide()
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song" };
        var settings = new WatchHistoryMenuStore(
            Path.Combine(_directory, "settings.json"),
            NullLogger<WatchHistoryMenuStore>.Instance);
        settings.SetFavoriteDislikeEnabled(true);
        var rules = new MediaVisibilityStore(
            Path.Combine(_directory, "rules.json"),
            NullLogger<MediaVisibilityStore>.Instance);
        rules.AddPersonal(new MediaVisibilityRule(
            Guid.NewGuid(), song.Id, user.Id, null, null, null, null, DateTime.UtcNow)
        {
            PersonalItemName = song.Name,
            PersonalItemType = "Audio"
        });
        var visibility = new MediaVisibilityService(
            server.Library.Object,
            server.Users.Object,
            rules,
            NullLogger<MediaVisibilityService>.Instance);
        var service = new FavoriteDislikeService(
            server.UserData.Object,
            settings,
            rules,
            visibility,
            NullLogger<FavoriteDislikeService>.Instance);

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = song,
            UserData = new UserItemData { Key = "key", IsFavorite = false },
            SaveReason = UserDataSaveReason.UpdateUserRating,
            Keys = []
        });

        Assert.Single(rules.Rules);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }
}
