using System;
using System.IO;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.ProgressSync.Api;
using Jellyfin.Plugin.ProgressSync.Models;
using Jellyfin.Plugin.ProgressSync.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ProgressSync.Tests;

public sealed class PersonalMusicVisibilityControllerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ps-personal-music-" + Guid.NewGuid().ToString("N"));
    private readonly FakeServer _server = new();
    private readonly MediaVisibilityStore _store;
    private readonly MediaVisibilityService _service;
    private readonly User _alice;
    private readonly User _bob;

    public PersonalMusicVisibilityControllerTests()
    {
        _alice = _server.AddUser("alice");
        _bob = _server.AddUser("bob");
        _store = new MediaVisibilityStore(Path.Combine(_dir, "rules.json"), NullLogger<MediaVisibilityStore>.Instance);
        _server.Users.Setup(manager => manager.GetUserDto(It.IsAny<User>(), string.Empty))
            .Returns((User _, string _) => new UserDto { Policy = new UserPolicy() });
        _server.Users.Setup(manager => manager.UpdatePolicyAsync(It.IsAny<Guid>(), It.IsAny<UserPolicy>()))
            .Returns(Task.CompletedTask);
        _server.Library.Setup(manager => manager.UpdateItemAsync(
            It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _service = new MediaVisibilityService(
            _server.Library.Object, _server.Users.Object, _store, NullLogger<MediaVisibilityService>.Instance);
    }

    [Fact]
    public void HiddenMusic_IsOrderedMostRecentlyHiddenFirst()
    {
        var older = new MediaVisibilityRule(
            Guid.NewGuid(), Guid.NewGuid(), _alice.Id, null, null, null, null,
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
        {
            PersonalItemName = "Alpha",
            PersonalItemType = "Audio"
        };
        var newer = new MediaVisibilityRule(
            Guid.NewGuid(), Guid.NewGuid(), _alice.Id, null, null, null, null,
            new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc))
        {
            PersonalItemName = "Zulu",
            PersonalItemType = "Audio"
        };
        _store.AddPersonal(older);
        _store.AddPersonal(newer);

        var rules = As(_alice).Get().Value!;

        Assert.Equal(newer.Id, rules[0].Id);
        Assert.Equal(older.Id, rules[1].Id);
    }

    [Fact]
    public async Task UnhidingFavoriteDislikeClearsJellyfinFavorite()
    {
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        _server.Library.Setup(manager => manager.GetItemById<BaseItem>(song.Id)).Returns(song);
        _server.Data[(_alice.Id, song.Id)] = new UserItemData { Key = "key", IsFavorite = true };
        var rule = new MediaVisibilityRule(
            Guid.NewGuid(), song.Id, _alice.Id, null, null, null, null, DateTime.UtcNow)
        {
            PersonalItemName = song.Name,
            PersonalItemType = "Audio",
            IsFavoriteDislike = true
        };
        _store.AddPersonal(rule);

        Assert.Equal(204, Status(await As(_alice).Unhide(rule.Id, TestContext.Current.CancellationToken)));

        Assert.Empty(_store.Rules);
        Assert.True(_store.IsFavoriteHideSuppressed(_alice.Id, song.Id));
        Assert.False(_server.Data[(_alice.Id, song.Id)].IsFavorite);
    }

    [Fact]
    public async Task PersonalRules_AreIdempotentAndCannotRemoveOtherOrAdminRules()
    {
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        _server.Library.Setup(manager => manager.GetItemById<BaseItem>(song.Id)).Returns(song);
        var alice = As(_alice);
        var bob = As(_bob);
        var first = (await alice.Hide(song.Id, TestContext.Current.CancellationToken)).Value!;
        var second = (await alice.Hide(song.Id, TestContext.Current.CancellationToken)).Value!;
        Assert.Equal(first.Id, second.Id);
        Assert.Single(alice.Get().Value!);
        Assert.Empty(bob.Get().Value!);
        Assert.Equal(404, Status(await bob.Unhide(first.Id, TestContext.Current.CancellationToken)));

        var adminRule = new MediaVisibilityRule(Guid.NewGuid(), song.Id, _alice.Id, null, null, null, null, DateTime.UtcNow);
        _store.Add(adminRule);
        Assert.Equal(404, Status(await alice.Unhide(adminRule.Id, TestContext.Current.CancellationToken)));
        Assert.Equal(204, Status(await alice.Unhide(first.Id, TestContext.Current.CancellationToken)));
        Assert.Equal(adminRule, Assert.Single(_store.Rules));
    }

    [Fact]
    public async Task Hide_RequiresAuthenticatedUserAndAccessibleMusic()
    {
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        var album = _server.AddItem(new MusicAlbum { Id = Guid.NewGuid(), Name = "Album" });
        var movie = _server.AddItem(new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Name = "Movie" });
        _server.Hidden.Add((_alice.Id, song.Id));
        Assert.Equal(403, Status(As(null).Get()));
        Assert.Equal(404, Status(await As(_alice).Hide(song.Id, TestContext.Current.CancellationToken)));
        Assert.Equal(404, Status(await As(_alice).Hide(movie.Id, TestContext.Current.CancellationToken)));
        Assert.NotNull((await As(_alice).Hide(album.Id, TestContext.Current.CancellationToken)).Value);
    }

    [Fact]
    public async Task HiddenSong_UsesAlbumArtworkOnlyWhileTheAlbumIsAccessible()
    {
        var album = _server.AddItem(new MusicAlbum { Id = Guid.NewGuid(), Name = "Album" });
        var disc = _server.AddItem(new Folder { Id = Guid.NewGuid(), Name = "Disc", ParentId = album.Id });
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song", ParentId = disc.Id });
        _server.Library.Setup(manager => manager.GetItemById<BaseItem>(song.Id)).Returns(song);
        var alice = As(_alice);
        var rule = (await alice.Hide(song.Id, TestContext.Current.CancellationToken)).Value!;
        Assert.Equal(album.Id, rule.ArtworkItemId);
        Assert.Equal(album.Id, Assert.Single(alice.Get().Value!).ArtworkItemId);

        _server.Hidden.Add((_alice.Id, album.Id));
        Assert.Null(Assert.Single(alice.Get().Value!).ArtworkItemId);
        Assert.Empty(As(_bob).Get().Value!);
    }

    [Fact]
    public async Task VideoHides_ArePrivateIdempotentAndSeparateFromMusicAndAdminRules()
    {
        var movie = _server.AddItem(new Movie { Id = Guid.NewGuid(), Name = "Movie" });
        var series = _server.AddItem(new Series { Id = Guid.NewGuid(), Name = "Series" });
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        var alice = As(_alice);
        var bob = As(_bob);
        var token = TestContext.Current.CancellationToken;
        var first = (await alice.HideVideo(movie.Id, token)).Value!;
        var repeated = (await alice.HideVideo(movie.Id, token)).Value!;
        var show = (await alice.HideVideo(series.Id, token)).Value!;
        await alice.Hide(song.Id, token);

        Assert.Equal(first.Id, repeated.Id);
        Assert.Equal("Movie", first.ItemType);
        Assert.Equal("Series", show.ItemType);
        Assert.Equal(2, alice.GetVideos().Value!.Count);
        Assert.Single(alice.Get().Value!);
        Assert.Empty(bob.GetVideos().Value!);
        Assert.Equal(404, Status(await bob.Unhide(first.Id, token)));
        var adminRule = new MediaVisibilityRule(Guid.NewGuid(), movie.Id, _alice.Id, null, null, null, null, DateTime.UtcNow);
        _store.Add(adminRule);
        Assert.Equal(404, Status(await alice.Unhide(adminRule.Id, token)));
        Assert.Equal(204, Status(await alice.Unhide(first.Id, token)));
        Assert.Contains(adminRule, _store.Rules);
        Assert.Single(alice.GetVideos().Value!);
    }

    [Fact]
    public async Task AdminCanUnhideAnotherUsersPersonalRule()
    {
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        var token = TestContext.Current.CancellationToken;
        var bobRule = (await As(_bob).Hide(song.Id, token)).Value!;

        Assert.Equal(204, Status(await As(_alice).AdminUnhide(_bob.Id, bobRule.Id, token)));
        Assert.DoesNotContain(_store.Rules, rule => rule.Id == bobRule.Id);
    }

    [Fact]
    public async Task UserHides_RequireHistoryPermissionAndViewerItemAccess()
    {
        var movie = _server.AddItem(new Movie { Id = Guid.NewGuid(), Name = "Movie" });
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        var visibility = new WatchHistoryVisibilityStore(Path.Combine(_dir, "history.json"), NullLogger<WatchHistoryVisibilityStore>.Instance);
        var token = TestContext.Current.CancellationToken;
        await As(_bob).HideVideo(movie.Id, token);
        await As(_bob).Hide(song.Id, token);
        var alice = As(_alice);
        Assert.Equal(2, alice.GetUserHides(_bob.Id, visibility).Value!.Count);
        _server.Hidden.Add((_alice.Id, song.Id));
        Assert.Equal(movie.Id, Assert.Single(alice.GetUserHides(_bob.Id, visibility).Value!).ItemId);

        visibility.Save(new WatchHistoryVisibilitySettings(true, []));
        Assert.Equal(404, Status(alice.GetUserHides(_bob.Id, visibility)));
        Assert.Equal(403, Status(As(null).GetUserHides(_bob.Id, visibility)));
        Assert.Equal(2, As(_bob).GetUserHides(_bob.Id, visibility).Value!.Count);
        Assert.Equal(404, Status(alice.GetUserHides(Guid.NewGuid(), visibility)));
        visibility.Save(new WatchHistoryVisibilitySettings(true, [new WatchHistoryVisibilityRule(_alice.Id, [_bob.Id])]));
        Assert.Equal(movie.Id, Assert.Single(alice.GetUserHides(_bob.Id, visibility).Value!).ItemId);
    }

    [Fact]
    public async Task UserHides_IncludeViewerPersonalHidesWithoutExposingOtherInaccessibleItems()
    {
        var album = _server.AddItem(new MusicAlbum { Id = Guid.NewGuid(), Name = "Known album" });
        var privateAlbum = _server.AddItem(new MusicAlbum { Id = Guid.NewGuid(), Name = "Private album" });
        var token = TestContext.Current.CancellationToken;
        var alice = As(_alice);
        var bob = As(_bob);
        await alice.Hide(album.Id, token);
        album.Name = "Changed name not visible to Alice";
        await bob.Hide(album.Id, token);
        await bob.Hide(privateAlbum.Id, token);
        _server.Hidden.Add((_alice.Id, album.Id));
        _server.Hidden.Add((_alice.Id, privateAlbum.Id));
        var visibility = new WatchHistoryVisibilityStore(Path.Combine(_dir, "history.json"), NullLogger<WatchHistoryVisibilityStore>.Instance);

        var shown = Assert.Single(alice.GetUserHides(_bob.Id, visibility).Value!);
        Assert.Equal(album.Id, shown.ItemId);
        Assert.Equal("Known album", shown.ItemName);
        Assert.True(shown.IsHiddenForViewer);
        visibility.Save(new WatchHistoryVisibilitySettings(true, []));
        Assert.Equal(404, Status(alice.GetUserHides(_bob.Id, visibility)));
    }

    [Fact]
    public async Task HideVideo_RejectsMissingUserUnsupportedAndInaccessibleItems()
    {
        var movie = _server.AddItem(new Movie { Id = Guid.NewGuid(), Name = "Movie" });
        var series = _server.AddItem(new Series { Id = Guid.NewGuid(), Name = "Series" });
        var episode = _server.AddItem(new Episode { Id = Guid.NewGuid(), Name = "Episode" });
        var token = TestContext.Current.CancellationToken;
        _server.Hidden.Add((_alice.Id, series.Id));
        Assert.Equal(403, Status(As(null).GetVideos()));
        Assert.Equal(403, Status(await As(null).HideVideo(movie.Id, token)));
        Assert.Equal(404, Status(await As(_alice).HideVideo(series.Id, token)));
        Assert.Equal(404, Status(await As(_alice).HideVideo(episode.Id, token)));
        Assert.Equal(404, Status(await As(_alice).HideVideo(Guid.Empty, token)));
    }

    [Fact]
    public async Task Unhide_WhenApplyingFails_PreservesTheRuleForRetry()
    {
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        _server.Library.Setup(manager => manager.GetItemById<BaseItem>(song.Id)).Returns(song);
        var alice = As(_alice);
        var rule = (await alice.Hide(song.Id, TestContext.Current.CancellationToken)).Value!;
        _server.Library.Setup(manager => manager.UpdateItemAsync(
            It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("simulated failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => alice.Unhide(rule.Id, TestContext.Current.CancellationToken));

        Assert.Equal(rule.Id, Assert.Single(alice.Get().Value!).Id);
        Assert.Contains(Assert.Single(_store.Rules).VisibilityTag, song.Tags);
        var reloaded = new MediaVisibilityStore(Path.Combine(_dir, "rules.json"), NullLogger<MediaVisibilityStore>.Instance);
        Assert.Equal(rule.Id, Assert.Single(reloaded.Rules).Id);
        _server.Library.Setup(manager => manager.UpdateItemAsync(
            It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        Assert.Equal(204, Status(await alice.Unhide(rule.Id, TestContext.Current.CancellationToken)));
        Assert.Empty(song.Tags);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private PersonalMusicVisibilityController As(User? user)
    {
        var claims = user is null ? Array.Empty<Claim>() : [new Claim("Jellyfin-UserId", user.Id.ToString())];
        return new PersonalMusicVisibilityController(
            _server.Users.Object,
            _server.Library.Object,
            _store,
            _service,
            null!,
            _server.UserData.Object,
            null,
            null,
            new PluginLogStore())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) }
            }
        };
    }

    private static int? Status(ActionResult result) => (result as IStatusCodeActionResult)?.StatusCode;

    private static int? Status<T>(ActionResult<T> result) => (result.Result as IStatusCodeActionResult)?.StatusCode;
}
