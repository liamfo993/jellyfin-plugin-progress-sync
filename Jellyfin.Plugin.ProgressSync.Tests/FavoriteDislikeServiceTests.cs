using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.ProgressSync.Models;
using Jellyfin.Plugin.ProgressSync.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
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
    public async Task ReconcileAddsAlbumFavoriteAndRatingEventRemovesClearedFavorite()
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var album = new MusicAlbum { Id = Guid.NewGuid(), Name = "Album" };
        server.Library.Setup(manager => manager.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns(new QueryResult<BaseItem>([album]));
        server.Library.Setup(manager => manager.GetItemById<BaseItem>(album.Id, It.IsAny<User>()))
            .Returns(album);
        server.Data[(user.Id, album.Id)] = new UserItemData { Key = "key", IsFavorite = true };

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
            server.Users.Object,
            server.Library.Object,
            NullLogger<FavoriteDislikeService>.Instance);

        await service.ReconcileAsync(TestContext.Current.CancellationToken);
        var rule = Assert.Single(rules.Rules);
        Assert.True(rule.IsFavoriteDislike);
        Assert.Equal("MusicAlbum", rule.PersonalItemType);

        server.Data[(user.Id, album.Id)].IsFavorite = false;
        await service.ReconcileAsync(TestContext.Current.CancellationToken);
        Assert.Single(rules.Rules);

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

    [Fact]
    public async Task UpdateUserRatingFavoriteEventHidesWhenSnapshotIsStillFalse()
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song" };
        server.Data[(user.Id, song.Id)] = new UserItemData { Key = "key", IsFavorite = false };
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
            server.Users.Object,
            server.Library.Object,
            NullLogger<FavoriteDislikeService>.Instance);

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = song,
            UserData = new UserItemData { Key = "key", IsFavorite = true },
            SaveReason = UserDataSaveReason.UpdateUserRating,
            Keys = []
        });

        Assert.Single(rules.Rules);
    }

    [Theory]
    [InlineData(UserDataSaveReason.PlaybackStart)]
    [InlineData(UserDataSaveReason.PlaybackProgress)]
    [InlineData(UserDataSaveReason.PlaybackFinished)]
    public async Task PlaybackFavoriteEventsDoNotChangeHides(UserDataSaveReason reason)
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song" };
        server.Data[(user.Id, song.Id)] = new UserItemData { Key = "key", IsFavorite = true };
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
            server.Users.Object,
            server.Library.Object,
            NullLogger<FavoriteDislikeService>.Instance);

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = song,
            UserData = new UserItemData { Key = "key", IsFavorite = false },
            SaveReason = reason,
            Keys = []
        });

        Assert.Empty(rules.Rules);

        rules.AddPersonal(new MediaVisibilityRule(
            Guid.NewGuid(), song.Id, user.Id, null, null, null, null, DateTime.UtcNow)
        {
            PersonalItemName = song.Name,
            PersonalItemType = "Audio",
            IsFavoriteDislike = true
        });

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = song,
            UserData = new UserItemData { Key = "key", IsFavorite = false },
            SaveReason = reason,
            Keys = []
        });

        Assert.Single(rules.Rules);
    }

    [Fact]
    public async Task TransientUnfavoriteEventDoesNotRemoveVerifiedFavorite()
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song" };
        server.Data[(user.Id, song.Id)] = new UserItemData { Key = "key", IsFavorite = true };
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
            server.Users.Object,
            server.Library.Object,
            NullLogger<FavoriteDislikeService>.Instance);

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = song,
            UserData = new UserItemData { Key = "key", IsFavorite = true },
            SaveReason = UserDataSaveReason.UpdateUserRating,
            Keys = []
        });
        Assert.Single(rules.Rules);

        server.Data[(user.Id, song.Id)] = new UserItemData { Key = "key", IsFavorite = false };
        var flipBack = Task.Delay(100, TestContext.Current.CancellationToken).ContinueWith(
            _ =>
            {
                server.Data[(user.Id, song.Id)] = new UserItemData { Key = "key", IsFavorite = true };
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = song,
            UserData = new UserItemData { Key = "key", IsFavorite = false },
            SaveReason = UserDataSaveReason.UpdateUserRating,
            Keys = []
        });
        await flipBack;

        Assert.Single(rules.Rules);
    }

    [Fact]
    public async Task ReconcileDoesNotRemoveTransientUnfavoriteFavorite()
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song" };
        server.Library.Setup(manager => manager.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns(new QueryResult<BaseItem>([song]));
        server.Library.Setup(manager => manager.GetItemById<BaseItem>(song.Id, It.IsAny<User>()))
            .Returns(song);
        server.Data[(user.Id, song.Id)] = new UserItemData { Key = "key", IsFavorite = false };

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
            PersonalItemType = "Audio",
            IsFavoriteDislike = true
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
            server.Users.Object,
            server.Library.Object,
            NullLogger<FavoriteDislikeService>.Instance);

        var flipBack = Task.Delay(100, TestContext.Current.CancellationToken).ContinueWith(
            _ =>
            {
                server.Data[(user.Id, song.Id)] = new UserItemData { Key = "key", IsFavorite = true };
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        await service.ReconcileAsync(TestContext.Current.CancellationToken);
        await flipBack;

        Assert.Single(rules.Rules);
    }

    [Fact]
    public async Task ReconcileDoesNotRecreateExplicitlyUnhiddenFavorite()
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song" };
        server.Library.Setup(manager => manager.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns(new QueryResult<BaseItem>([song]));
        server.Data[(user.Id, song.Id)] = new UserItemData { Key = "key", IsFavorite = true };

        var settings = new WatchHistoryMenuStore(
            Path.Combine(_directory, "settings.json"),
            NullLogger<WatchHistoryMenuStore>.Instance);
        settings.SetFavoriteDislikeEnabled(true);
        var rules = new MediaVisibilityStore(
            Path.Combine(_directory, "rules.json"),
            NullLogger<MediaVisibilityStore>.Instance);
        rules.SuppressFavoriteHide(user.Id, song.Id);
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
            server.Users.Object,
            server.Library.Object,
            NullLogger<FavoriteDislikeService>.Instance);

        await service.ReconcileAsync(TestContext.Current.CancellationToken);

        Assert.Empty(rules.Rules);
    }

    [Fact]
    public async Task ReconcileRemovesFavoriteHidesWhenIntegrationIsDisabled()
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song" };
        var settings = new WatchHistoryMenuStore(
            Path.Combine(_directory, "settings.json"),
            NullLogger<WatchHistoryMenuStore>.Instance);
        settings.SetFavoriteDislikeEnabled(false);
        var rules = new MediaVisibilityStore(
            Path.Combine(_directory, "rules.json"),
            NullLogger<MediaVisibilityStore>.Instance);
        rules.AddPersonal(new MediaVisibilityRule(
            Guid.NewGuid(), song.Id, user.Id, null, null, null, null, DateTime.UtcNow)
        {
            PersonalItemName = song.Name,
            PersonalItemType = "Audio",
            IsFavoriteDislike = true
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
            server.Users.Object,
            server.Library.Object,
            NullLogger<FavoriteDislikeService>.Instance);

        await service.ReconcileAsync(TestContext.Current.CancellationToken);

        Assert.Empty(rules.Rules);
    }

    [Fact]
    public async Task PlaylistModeAddsFavoriteToLikedSongsPlaylist()
    {
        var server = new FakeServer();
        var user = server.AddUser("alice");
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song" };
        server.Data[(user.Id, song.Id)] = new UserItemData { Key = "key", IsFavorite = true };

        var settings = new WatchHistoryMenuStore(
            Path.Combine(_directory, "settings.json"),
            NullLogger<WatchHistoryMenuStore>.Instance);
        settings.SetPlaylistDislikeEnabled(true);

        var rules = new MediaVisibilityStore(
            Path.Combine(_directory, "rules.json"),
            NullLogger<MediaVisibilityStore>.Instance);
        var visibility = new MediaVisibilityService(
            server.Library.Object,
            server.Users.Object,
            rules,
            NullLogger<MediaVisibilityService>.Instance);
        var playlists = new Mock<IPlaylistManager>();
        var liked = new Playlist
        {
            Id = Guid.NewGuid(),
            Name = "Liked songs",
            OwnerUserId = user.Id
        };
        playlists.Setup(manager => manager.GetPlaylists(user.Id))
            .Returns([]);
        playlists.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ReturnsAsync(new PlaylistCreationResult(liked.Id.ToString("N")));
        playlists.Setup(manager => manager.GetPlaylistForUser(user.Id, liked.Id))
            .Returns(liked);
        var appPaths = new Mock<IApplicationPaths>();
        appPaths.SetupGet(paths => paths.PluginConfigurationsPath).Returns(_directory);
        var automation = new PersonalVisibilityAutomationService(
            appPaths.Object,
            rules,
            server.Library.Object);

        var service = new FavoriteDislikeService(
            server.UserData.Object,
            settings,
            rules,
            visibility,
            automation,
            server.Users.Object,
            server.Library.Object,
            playlists.Object,
            NullLogger<FavoriteDislikeService>.Instance,
            new PluginLogStore());

        await service.HandleAsync(new UserDataSaveEventArgs
        {
            UserId = user.Id,
            Item = song,
            UserData = new UserItemData { Key = "key", IsFavorite = true },
            SaveReason = UserDataSaveReason.UpdateUserRating,
            Keys = []
        });

        playlists.Verify(manager => manager.AddItemToPlaylistAsync(
            liked.Id,
            It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(song.Id)),
            null,
            user.Id), Times.Once);
        Assert.Empty(rules.Rules);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }
}
