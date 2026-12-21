using System;
using System.IO;
using System.Linq;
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
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ProgressSync.Tests;

public sealed class PersonalVisibilityAutomationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ps-hide-automation-" + Guid.NewGuid().ToString("N"));
    private readonly FakeServer _server = new();
    private readonly MediaVisibilityStore _rules;
    private readonly MediaVisibilityService _visibility;
    private readonly PersonalVisibilityAutomationService _automation;
    private readonly User _alice;
    private readonly User _bob;
    private readonly User _shared;

    public PersonalVisibilityAutomationTests()
    {
        _alice = _server.AddUser("alice");
        _bob = _server.AddUser("bob");
        _shared = _server.AddUser("shared");
        _rules = new MediaVisibilityStore(Path.Combine(_dir, "rules.json"), NullLogger<MediaVisibilityStore>.Instance);
        _automation = new PersonalVisibilityAutomationService(Path.Combine(_dir, "automation.json"), _rules, _server.Library.Object, _ => true);
        _server.Users.Setup(manager => manager.GetUserDto(It.IsAny<User>(), string.Empty))
            .Returns((User _, string _) => new UserDto { Policy = new UserPolicy() });
        _server.Users.Setup(manager => manager.UpdatePolicyAsync(It.IsAny<Guid>(), It.IsAny<UserPolicy>()))
            .Returns(Task.CompletedTask);
        _server.Library.Setup(manager => manager.UpdateItemAsync(
            It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _visibility = new MediaVisibilityService(_server.Library.Object, _server.Users.Object, _rules, NullLogger<MediaVisibilityService>.Instance);
    }

    [Fact]
    public async Task Sync_TracksSourcesAndAllowsSharedUserToUnhide()
    {
        var token = TestContext.Current.CancellationToken;
        await ConfigureAsync();
        var movie = _server.AddItem(new Movie { Id = Guid.NewGuid(), Name = "Movie" });
        var aliceRule = (await As(_alice).HideVideo(movie.Id, token)).Value!;
        var sharedRule = Assert.Single(As(_shared).GetVideos().Value!);
        var bobRule = (await As(_bob).HideVideo(movie.Id, token)).Value!;
        await As(_alice).Unhide(aliceRule.Id, token);
        Assert.Single(As(_shared).GetVideos().Value!);
        await As(_shared).Unhide(sharedRule.Id, token);
        Assert.Empty(As(_shared).GetVideos().Value!);
        await As(_alice).HideVideo(movie.Id, token);
        Assert.Single(As(_shared).GetVideos().Value!);
        await As(_bob).Unhide(bobRule.Id, token);
        Assert.Single(As(_shared).GetVideos().Value!);
        await As(_alice).Unhide(Assert.Single(As(_alice).GetVideos().Value!).Id, token);
        Assert.Empty(As(_shared).GetVideos().Value!);
    }

    [Fact]
    public async Task Sync_NewAlbumHideAppliesTargetTagsToAlbumAndTracks()
    {
        var token = TestContext.Current.CancellationToken;
        await ConfigureAsync();
        var album = _server.AddItem(new MusicAlbum { Id = Guid.NewGuid(), Name = "Album" });
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song", ParentId = album.Id };
        var sharedPolicy = new UserPolicy();
        _server.Users.Setup(manager => manager.GetUserDto(_shared, string.Empty))
            .Returns(new UserDto { Policy = sharedPolicy });
        _server.Library.Setup(manager => manager.GetItemById<BaseItem>(album.Id)).Returns(album);
        _server.Library.Setup(manager => manager.GetItemsResult(It.Is<InternalItemsQuery>(query => query.ParentId == album.Id)))
            .Returns(new QueryResult<BaseItem>([song]));

        await As(_alice).Hide(album.Id, token);

        var targetRule = Assert.Single(_rules.Rules, rule => rule.UserId == _shared.Id);
        Assert.True(targetRule.IsSyncedPersonalHide);
        Assert.Equal(album.Id, targetRule.ItemId);
        Assert.Contains(targetRule.VisibilityTag, album.Tags);
        Assert.Contains(targetRule.VisibilityTag, song.Tags);
        Assert.Contains(targetRule.VisibilityTag, sharedPolicy.BlockedTags);

        _server.Hidden.Add((_alice.Id, album.Id));
        var historyVisibility = new WatchHistoryVisibilityStore(Path.Combine(_dir, "history.json"), NullLogger<WatchHistoryVisibilityStore>.Instance);
        var viewer = new PersonalMusicVisibilityController(_server.Users.Object, _server.Library.Object, _rules, _visibility);
        viewer.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", _alice.Id.ToString())], "Test"))
            }
        };
        var displayed = Assert.Single(viewer.GetUserHides(_shared.Id, historyVisibility).Value!);
        Assert.Equal(album.Id, displayed.ItemId);
        Assert.True(displayed.IsHiddenForViewer);
    }

    [Fact]
    public async Task Sync_DoesNotRemoveAnExistingIndependentSharedHide()
    {
        var token = TestContext.Current.CancellationToken;
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        var sharedRule = (await As(_shared).Hide(song.Id, token)).Value!;
        await ConfigureAsync();
        var sourceRule = (await As(_alice).Hide(song.Id, token)).Value!;
        await As(_alice).Unhide(sourceRule.Id, token);
        Assert.Equal(sharedRule.Id, Assert.Single(As(_shared).Get().Value!).Id);
    }

    [Fact]
    public async Task SyncExisting_CopiesSelectedPersonalHidesOnlyAndIsIdempotent()
    {
        var token = TestContext.Current.CancellationToken;
        var other = _server.AddUser("other");
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        var album = _server.AddItem(new MusicAlbum { Id = Guid.NewGuid(), Name = "Album" });
        var movie = _server.AddItem(new Movie { Id = Guid.NewGuid(), Name = "Movie" });
        var series = _server.AddItem(new Series { Id = Guid.NewGuid(), Name = "Series" });
        var unrelated = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Unrelated" });
        var independent = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Independent" });
        var aliceSong = (await As(_alice).Hide(song.Id, token)).Value!;
        var bobSong = (await As(_bob).Hide(song.Id, token)).Value!;
        await As(_bob).Hide(album.Id, token);
        await As(_alice).HideVideo(movie.Id, token);
        await As(_bob).HideVideo(series.Id, token);
        await As(other).Hide(unrelated.Id, token);
        var sharedRule = (await As(_shared).Hide(independent.Id, token)).Value!;
        await As(_alice).Hide(independent.Id, token);
        var adminRule = new MediaVisibilityRule(Guid.NewGuid(), Guid.NewGuid(), _alice.Id, null, null, null, null, DateTime.UtcNow);
        _rules.Add(adminRule);
        await ConfigureAsync();
        Assert.Single(As(_shared).Get().Value!);
        var controller = new PersonalVisibilityAutomationController(_server.Users.Object, _automation, _visibility);
        var request = new SyncExistingHidesRequest { SourceUserIds = [_alice.Id, _bob.Id], TargetUserId = _shared.Id };
        Assert.IsType<NoContentResult>(await controller.SyncExisting(request, token));
        Assert.IsType<NoContentResult>(await controller.SyncExisting(request, token));
        Assert.Equal(3, As(_shared).Get().Value!.Count);
        Assert.Equal(2, As(_shared).GetVideos().Value!.Count);
        Assert.DoesNotContain(_rules.Rules, rule => rule.UserId == _shared.Id && rule.ItemId == unrelated.Id);
        Assert.DoesNotContain(_rules.Rules, rule => rule.UserId == _shared.Id && rule.ItemId == adminRule.ItemId);
        Assert.Equal(sharedRule.Id, _rules.Rules.Single(rule => rule.UserId == _shared.Id && rule.ItemId == independent.Id).Id);
        Assert.Empty((await _automation.GetAsync(token)).ReviewItems);
        await As(_alice).Unhide(aliceSong.Id, token);
        Assert.Contains(As(_shared).Get().Value!, rule => rule.ItemId == song.Id);
        await As(_bob).Unhide(bobSong.Id, token);
        Assert.DoesNotContain(As(_shared).Get().Value!, rule => rule.ItemId == song.Id);
    }

    [Fact]
    public async Task SyncExisting_RequiresEnabledSyncAndRetriesFailedApplication()
    {
        var token = TestContext.Current.CancellationToken;
        var controller = new PersonalVisibilityAutomationController(_server.Users.Object, _automation, _visibility);
        var request = new SyncExistingHidesRequest { SourceUserIds = [_alice.Id, _bob.Id], TargetUserId = _shared.Id };
        Assert.IsType<ConflictObjectResult>(await controller.SyncExisting(request, token));
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        await As(_alice).Hide(song.Id, token);
        await ConfigureAsync();
        Assert.IsType<ConflictObjectResult>(await controller.SyncExisting(request with { TargetUserId = _alice.Id }, token));
        Assert.Empty(As(_shared).Get().Value!);
        _server.Users.Setup(manager => manager.UpdatePolicyAsync(It.IsAny<Guid>(), It.IsAny<UserPolicy>()))
            .ThrowsAsync(new InvalidOperationException("simulated failure"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SyncExisting(request, token));
        _server.Users.Setup(manager => manager.UpdatePolicyAsync(It.IsAny<Guid>(), It.IsAny<UserPolicy>()))
            .Returns(Task.CompletedTask);
        Assert.IsType<NoContentResult>(await controller.SyncExisting(request, token));
        Assert.Single(As(_shared).Get().Value!);
    }

    [Fact]
    public async Task Review_CountsExistingHidesOnlyWhenANewSelectedUserHidesAndPersistsQueue()
    {
        var token = TestContext.Current.CancellationToken;
        var album = _server.AddItem(new MusicAlbum { Id = Guid.NewGuid(), Name = "Album" });
        await As(_alice).Hide(album.Id, token);
        await ConfigureAsync();
        Assert.Empty((await _automation.GetAsync(token)).ReviewItems);
        await As(_bob).Hide(album.Id, token);
        var queued = Assert.Single((await _automation.GetAsync(token)).ReviewItems);
        Assert.Equal(album.Id, queued.ItemId);
        Assert.Equal(2, queued.HideCount);
        using var reloaded = new PersonalVisibilityAutomationService(Path.Combine(_dir, "automation.json"), _rules, _server.Library.Object);
        Assert.Equal(album.Id, Assert.Single((await reloaded.GetAsync(token)).ReviewItems).ItemId);
    }

    [Fact]
    public async Task Delete_RequiresReviewAndDeletesAlbumSongsWithoutDeletingAlbumDirectory()
    {
        var token = TestContext.Current.CancellationToken;
        await ConfigureAsync();
        var album = _server.AddItem(new MusicAlbum { Id = Guid.NewGuid(), Name = "Album" });
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "song.mp3");
        await File.WriteAllTextAsync(path, "test", token);
        var song = new Audio { Id = Guid.NewGuid(), Name = "Song", ParentId = album.Id, Path = path };
        _server.Library.Setup(manager => manager.GetItemById<BaseItem>(album.Id)).Returns(album);
        _server.Library.Setup(manager => manager.GetItemsResult(It.Is<InternalItemsQuery>(query => query.ParentId == album.Id)))
            .Returns(new QueryResult<BaseItem>([song]));
        _server.Library.Setup(manager => manager.DeleteItem(song, It.IsAny<DeleteOptions>()))
            .Callback<BaseItem, DeleteOptions>((_, _) => File.Delete(path));
        Assert.False(await _automation.DeleteAsync(album.Id, token));
        _server.Library.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        await As(_alice).Hide(album.Id, token);
        await As(_bob).Hide(album.Id, token);
        Assert.True(await _automation.DeleteAsync(album.Id, token));
        _server.Library.Verify(manager => manager.DeleteItem(song, It.Is<DeleteOptions>(options => options.DeleteFileLocation && !options.DeleteFromExternalProvider)), Times.Once);
        _server.Library.Verify(manager => manager.DeleteItem(album, It.Is<DeleteOptions>(options => !options.DeleteFileLocation && !options.DeleteFromExternalProvider)), Times.Once);
        Assert.Empty((await _automation.GetAsync(token)).ReviewItems);
        Assert.DoesNotContain(_rules.Rules, rule => rule.ItemId == album.Id);
    }

    [Fact]
    public async Task Delete_InvalidAlbumTrackDoesNotDeleteAnySongsAndKeepsReview()
    {
        var token = TestContext.Current.CancellationToken;
        await ConfigureAsync();
        var album = _server.AddItem(new MusicAlbum { Id = Guid.NewGuid(), Name = "Album" });
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "good.mp3");
        await File.WriteAllTextAsync(path, "test", token);
        var good = new Audio { Id = Guid.NewGuid(), Name = "Good", Path = path };
        var missing = new Audio { Id = Guid.NewGuid(), Name = "Missing" };
        _server.Library.Setup(manager => manager.GetItemById<BaseItem>(album.Id)).Returns(album);
        _server.Library.Setup(manager => manager.GetItemsResult(It.Is<InternalItemsQuery>(query => query.ParentId == album.Id)))
            .Returns(new QueryResult<BaseItem>([good, missing]));
        await As(_alice).Hide(album.Id, token);
        await As(_bob).Hide(album.Id, token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _automation.DeleteAsync(album.Id, token));
        _server.Library.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        Assert.Single((await _automation.GetAsync(token)).ReviewItems);
    }

    [Fact]
    public async Task Delete_FileStillPresentReportsFailureAndKeepsReview()
    {
        var token = TestContext.Current.CancellationToken;
        await ConfigureAsync();
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "song.mp3");
        await File.WriteAllTextAsync(path, "test", token);
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song", Path = path });
        _server.Library.Setup(manager => manager.GetItemById<BaseItem>(song.Id)).Returns(song);
        await As(_alice).Hide(song.Id, token);
        await As(_bob).Hide(song.Id, token);
        await Assert.ThrowsAsync<IOException>(() => _automation.DeleteAsync(song.Id, token));
        Assert.Single((await _automation.GetAsync(token)).ReviewItems);
    }

    [Fact]
    public async Task Settings_RejectInvalidThresholdAndTarget()
    {
        var token = TestContext.Current.CancellationToken;
        var controller = new PersonalVisibilityAutomationController(_server.Users.Object, _automation, _visibility);
        var invalidReview = await controller.Put(new PersonalVisibilityAutomationSettings
        {
            ReviewEnabled = true, ReviewUserIds = [_alice.Id, _bob.Id], Threshold = 3
        }, token);
        Assert.IsType<BadRequestObjectResult>(invalidReview);
        var invalidSync = await controller.Put(new PersonalVisibilityAutomationSettings
        {
            SyncEnabled = true, SourceUserIds = [_alice.Id], TargetUserId = _alice.Id
        }, token);
        Assert.IsType<BadRequestObjectResult>(invalidSync);
        Assert.False((await _automation.GetAsync(token)).Settings.SyncEnabled);
    }

    [Fact]
    public async Task ControllerActivation_UsesAutomationConstructor()
    {
        var token = TestContext.Current.CancellationToken;
        await ConfigureAsync();
        var song = _server.AddItem(new Audio { Id = Guid.NewGuid(), Name = "Song" });
        var services = new ServiceCollection()
            .AddSingleton(_server.Users.Object)
            .AddSingleton(_server.Library.Object)
            .AddSingleton(_rules)
            .AddSingleton(_visibility)
            .AddSingleton(_automation)
            .AddSingleton(new WatchHistoryMenuStore(
                Path.Combine(Path.GetTempPath(), "ps-controller-test-" + Guid.NewGuid().ToString("N") + ".json"),
                NullLogger<WatchHistoryMenuStore>.Instance))
            .BuildServiceProvider();
        var factory = ActivatorUtilities.CreateFactory(typeof(PersonalMusicVisibilityController), Type.EmptyTypes);
        var controller = Assert.IsType<PersonalMusicVisibilityController>(factory(services, []));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", _alice.Id.ToString())], "Test"))
            }
        };
        await controller.Hide(song.Id, token);
        Assert.Single(As(_shared).Get().Value!);
    }

    public void Dispose()
    {
        _automation.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private Task ConfigureAsync() => _automation.SetAsync(new PersonalVisibilityAutomationSettings
    {
        ReviewEnabled = true,
        ReviewUserIds = [_alice.Id, _bob.Id],
        Threshold = 2,
        SyncEnabled = true,
        SourceUserIds = [_alice.Id, _bob.Id],
        TargetUserId = _shared.Id
    }, TestContext.Current.CancellationToken);

    private PersonalMusicVisibilityController As(User user)
    {
        var claims = new[] { new Claim("Jellyfin-UserId", user.Id.ToString()) };
        return new PersonalMusicVisibilityController(_server.Users.Object, _server.Library.Object, _rules, _visibility, _automation)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) }
            }
        };
    }
}
