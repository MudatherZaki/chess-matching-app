using ChessApp.Backend.Data;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Models;
using ChessApp.Backend.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using Xunit;

namespace ChessApp.Backend.Tests;

public class QuickMatchServiceTests
{
    private static readonly GeometryFactory Geometry = new(new PrecisionModel(), 4326);

    private readonly ApplicationDbContext _db;
    private readonly GatheringServiceTests.RecordingNotifier _notifier = new();
    private readonly GatheringServiceTests.RecordingPushQueue _push = new();
    private readonly QuickMatchService _service;

    public QuickMatchServiceTests()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new ApplicationDbContext(options);
        var gatherings = new GatheringService(_db, _notifier, _push, NullLogger<GatheringService>.Instance);
        _service = new QuickMatchService(_db, gatherings, _notifier, _push, NullLogger<QuickMatchService>.Instance);
    }

    private async Task<User> AddUserAsync(string username, bool beacon = true)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = $"{username}@example.com",
            Username = username,
            PasswordHash = "x",
            EmailVerifiedAt = DateTime.UtcNow,
        };
        if (beacon)
        {
            user.IsAvailable = true;
            user.AvailabilityExpiresAt = DateTime.UtcNow.AddHours(2);
            user.Location = Geometry.CreatePoint(new Coordinate(31.2357, 30.0444));
        }
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
    }

    private static SendQuickMatchRequest To(User recipient, int boards = 1) => new()
    {
        RecipientId = recipient.Id,
        BoardCount = boards,
        Latitude = 30.05,
        Longitude = 31.24
    };

    [Fact]
    public async Task Send_ToLiveBeacon_ReachesThemWithDistance()
    {
        var me = await AddUserAsync("me", beacon: false);
        var them = await AddUserAsync("them");

        var sent = await _service.SendAsync(me.Id, To(them));

        Assert.Equal("pending", sent.Status);
        Assert.True(sent.DistanceKm > 0);
        Assert.Contains((them.Id, "QuickMatchReceived"), _notifier.Sent);
        Assert.True(sent.ExpiresAt <= DateTime.UtcNow + QuickMatchService.RequestLifetime);
    }

    [Fact]
    public async Task Send_ToSomeoneWhoseBeaconIsOff_IsRefused()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them", beacon: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SendAsync(me.Id, To(them)));
    }

    [Fact]
    public async Task Send_ToSomeoneWhoBlockedYou_LooksLikeTheyreNotThere()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        _db.Blocks.Add(new Block { Id = Guid.NewGuid(), BlockerId = them.Id, BlockedId = me.Id });
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<KeyNotFoundException>(() => _service.SendAsync(me.Id, To(them)));
    }

    [Fact]
    public async Task OnlyOneOutgoingRequestAtATime()
    {
        var me = await AddUserAsync("me");
        var first = await AddUserAsync("first");
        var second = await AddUserAsync("second");

        var sent = await _service.SendAsync(me.Id, To(first));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SendAsync(me.Id, To(second)));

        await _service.CancelAsync(sent.Id, me.Id);
        await _service.SendAsync(me.Id, To(second));
    }

    [Fact]
    public async Task Accept_StartsAGatheringWhereTheAccepterIs_WithBothOfThem()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        var sent = await _service.SendAsync(me.Id, To(them, boards: 1));

        var accepted = await _service.AcceptAsync(sent.Id, them.Id, new AcceptQuickMatchRequest { BoardCount = 2 });

        Assert.Equal("accepted", accepted.Status);
        var gathering = await _db.Gatherings.Include(g => g.Members).SingleAsync(g => g.Id == accepted.GatheringId);
        Assert.Equal(GatheringStatus.Gathered, gathering.Status);
        Assert.Equal(them.Id, gathering.HostId);
        Assert.Equal("@them's spot", gathering.VenueName);
        Assert.Equal(them.Location, gathering.Location);
        Assert.Equal(3, gathering.BoardCount);
        Assert.Equal(new[] { me.Id, them.Id }.OrderBy(x => x), gathering.Members.Select(m => m.UserId).OrderBy(x => x));
        Assert.True(gathering.StartsAt <= DateTime.UtcNow);
        Assert.Contains((me.Id, "QuickMatchResolved:accepted"), _notifier.Sent);
    }

    [Fact]
    public async Task Accept_TurnsBothBeaconsOff_AndCancelsTheirOtherQuickMatches()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        var someoneElse = await AddUserAsync("someone");
        var mine = await _service.SendAsync(me.Id, To(them));
        var theirOther = await _service.SendAsync(someoneElse.Id, To(them));

        await _service.AcceptAsync(mine.Id, them.Id, new AcceptQuickMatchRequest());

        Assert.False((await _db.Users.FindAsync(me.Id))!.IsAvailable);
        var themNow = (await _db.Users.FindAsync(them.Id))!;
        Assert.False(themNow.IsAvailable);
        Assert.Null(themNow.AvailabilityExpiresAt);
        Assert.Contains((me.Id, "BeaconOff"), _notifier.Sent);
        Assert.Contains((them.Id, "BeaconOff"), _notifier.Sent);
        Assert.Equal(QuickMatchStatus.Cancelled, (await _db.QuickMatchRequests.FindAsync(theirOther.Id))!.Status);
        Assert.Contains((someoneElse.Id, "QuickMatchResolved:cancelled"), _notifier.Sent);

        // And nobody can quick match them while they play
        var late = await AddUserAsync("late");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SendAsync(late.Id, To(them)));
    }

    [Fact]
    public async Task OnlyTheRecipientCanAccept()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        var sent = await _service.SendAsync(me.Id, To(them));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            _service.AcceptAsync(sent.Id, me.Id, new AcceptQuickMatchRequest()));
    }

    [Fact]
    public async Task Decline_TellsTheSender()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        var sent = await _service.SendAsync(me.Id, To(them));

        var declined = await _service.DeclineAsync(sent.Id, them.Id);

        Assert.Equal("declined", declined.Status);
        Assert.Contains((me.Id, "QuickMatchResolved:declined"), _notifier.Sent);
        Assert.Empty(_db.Gatherings);
    }

    [Fact]
    public async Task ExpiredRequests_CantBeAccepted_AndAreSweptUp()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        var sent = await _service.SendAsync(me.Id, To(them));
        var stored = (await _db.QuickMatchRequests.FindAsync(sent.Id))!;
        stored.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await _db.SaveChangesAsync();

        Assert.Empty((await _service.GetMineAsync(them.Id)).Incoming);
        Assert.Equal(1, await _service.ExpireStaleAsync());
        Assert.Contains((me.Id, "QuickMatchResolved:expired"), _notifier.Sent);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.AcceptAsync(sent.Id, them.Id, new AcceptQuickMatchRequest()));
    }

    [Fact]
    public async Task GetMine_ShowsIncomingAndOutgoing()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        var sent = await _service.SendAsync(me.Id, To(them));

        Assert.Equal(sent.Id, (await _service.GetMineAsync(me.Id)).Outgoing!.Id);
        Assert.Equal(sent.Id, Assert.Single((await _service.GetMineAsync(them.Id)).Incoming).Id);
    }

    [Fact]
    public async Task Send_PushesTheRecipient_OnlyForAsLongAsItLasts()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");

        var sent = await _service.SendAsync(me.Id, To(them));

        var push = _push.Single(PushKind.QuickMatchRequest);
        Assert.Equal(new[] { them.Id }, push.UserIds);
        Assert.Equal("@me", push.Args["name"]);
        Assert.Equal(sent.Id.ToString(), push.Data["requestId"]);
        Assert.Equal(QuickMatchService.RequestLifetime, push.TimeToLive);
    }

    [Fact]
    public async Task Accept_PushesTheSender_WithTheNewGathering()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        var sent = await _service.SendAsync(me.Id, To(them));

        var accepted = await _service.AcceptAsync(sent.Id, them.Id, new AcceptQuickMatchRequest());

        var push = _push.Single(PushKind.QuickMatchAccepted);
        Assert.Equal(new[] { me.Id }, push.UserIds);
        Assert.Equal("quick_match_accepted", push.Data["type"]);
        Assert.Equal(accepted.GatheringId.ToString(), push.Data["gatheringId"]);
    }
}
