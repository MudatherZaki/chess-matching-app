using ChessApp.Backend.Data;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Models;
using ChessApp.Backend.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using Xunit;

namespace ChessApp.Backend.Tests;

public class GatheringServiceTests
{
    private static readonly GeometryFactory Geometry = new(new PrecisionModel(), 4326);

    internal sealed class RecordingNotifier : IGatheringNotifier
    {
        public List<(Guid UserId, string Event)> Sent { get; } = new();

        public Task JoinRequestReceivedAsync(IEnumerable<Guid> memberIds, JoinRequestReceivedPayload payload)
        {
            Sent.AddRange(memberIds.Select(id => (id, "JoinRequestReceived")));
            return Task.CompletedTask;
        }

        public Task JoinRequestResolvedAsync(Guid requesterId, JoinRequestResolvedPayload payload)
        {
            Sent.Add((requesterId, $"JoinRequestResolved:{payload.Status}"));
            return Task.CompletedTask;
        }

        public Task GatheringUpdatedAsync(IEnumerable<Guid> memberIds, GatheringUpdatedPayload payload)
        {
            Sent.AddRange(memberIds.Select(id => (id, "GatheringUpdated")));
            return Task.CompletedTask;
        }

        public Task BeaconsOffAsync(IEnumerable<Guid> userIds)
        {
            Sent.AddRange(userIds.Select(id => (id, "BeaconOff")));
            return Task.CompletedTask;
        }

        public Task QuickMatchReceivedAsync(Guid recipientId, QuickMatchDto request)
        {
            Sent.Add((recipientId, "QuickMatchReceived"));
            return Task.CompletedTask;
        }

        public Task QuickMatchResolvedAsync(IEnumerable<Guid> userIds, QuickMatchResolvedPayload payload)
        {
            Sent.AddRange(userIds.Select(id => (id, $"QuickMatchResolved:{payload.Status}")));
            return Task.CompletedTask;
        }

        public Task GatheringMessageReceivedAsync(IEnumerable<Guid> memberIds, GatheringMessageReceivedPayload payload)
        {
            Sent.AddRange(memberIds.Select(id => (id, $"GatheringMessageReceived:{payload.Message.Body}")));
            return Task.CompletedTask;
        }

        public Task StillPlayingCheckAsync(IEnumerable<Guid> memberIds, StillPlayingCheckPayload payload)
        {
            Sent.AddRange(memberIds.Select(id => (id, "StillPlayingCheck")));
            return Task.CompletedTask;
        }

        public Task GatheringChatReceiptAsync(IEnumerable<Guid> memberIds, GatheringChatReceiptPayload payload)
        {
            Sent.AddRange(memberIds.Select(id => (id, $"GatheringChatReceipt:{payload.UserId}")));
            return Task.CompletedTask;
        }
    }

    internal sealed class RecordingPushQueue : IPushQueue
    {
        public List<PushNotice> Notices { get; } = new();

        public void Enqueue(PushNotice notice) => Notices.Add(notice);

        public PushNotice Single(PushKind kind) => Assert.Single(Notices, n => n.Kind == kind);
    }

    private readonly ApplicationDbContext _db;
    private readonly RecordingNotifier _notifier = new();
    private readonly RecordingPushQueue _push = new();
    private readonly GatheringService _service;

    public GatheringServiceTests()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new ApplicationDbContext(options);
        _service = new GatheringService(_db, _notifier, _push, NullLogger<GatheringService>.Instance);
    }

    private async Task<User> AddUserAsync(string username)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = $"{username}@example.com",
            Username = username,
            PasswordHash = "x",
            Location = Geometry.CreatePoint(new Coordinate(31.2357, 30.0444))
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
    }

    private static CreateGatheringRequest Tonight(int startHour = 1, int hours = 2) => new()
    {
        VenueName = "Cafe Riche",
        Latitude = 30.0500,
        Longitude = 31.2400,
        StartsAt = DateTime.UtcNow.AddHours(startHour),
        EndsAt = DateTime.UtcNow.AddHours(startHour + hours),
        Note = "Bringing two boards"
    };

    [Fact]
    public async Task Create_AddsHostAsOnlyMember_AndIsOpen()
    {
        var host = await AddUserAsync("host");

        var gathering = await _service.CreateAsync(host.Id, Tonight());

        Assert.Equal("open", gathering.Status);
        Assert.True(gathering.IsHost);
        Assert.Equal(host.Id, Assert.Single(gathering.Members).Id);
        Assert.Equal("Cafe Riche", gathering.VenueName);
    }

    [Fact]
    public async Task NonMembers_SeeOnlyApproximateLocation()
    {
        var host = await AddUserAsync("host");
        var other = await AddUserAsync("other");
        var created = await _service.CreateAsync(host.Id, Tonight());

        var seen = await _service.GetAsync(created.Id, other.Id);

        Assert.Null(seen.VenueName);
        Assert.Null(seen.Location);
        Assert.Equal(30.05, seen.ApproximateLocation.Latitude);
        Assert.Equal(31.24, seen.ApproximateLocation.Longitude);
        Assert.NotNull(seen.DistanceKm);
        Assert.Equal(0, seen.DistanceKm!.Value % 0.5m);
    }

    [Fact]
    public async Task OneApproval_LetsSomeoneIn_EvenAfterAnotherMemberSaidNo()
    {
        var host = await AddUserAsync("host");
        var friend = await AddUserAsync("friend");
        var newcomer = await AddUserAsync("newcomer");
        var gathering = await _service.CreateAsync(host.Id, Tonight());

        var first = await _service.RequestToJoinAsync(gathering.Id, friend.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(first.Id, host.Id);

        var request = await _service.RequestToJoinAsync(gathering.Id, newcomer.Id, new JoinGatheringRequest());
        var afterNo = await _service.RejectAsync(request.Id, host.Id);
        Assert.Equal("pending", afterNo.Status);

        var approved = await _service.ApproveAsync(request.Id, friend.Id);

        Assert.Equal("approved", approved.Status);
        var seen = await _service.GetAsync(gathering.Id, newcomer.Id);
        Assert.Equal("gathered", seen.Status);
        Assert.Equal(3, seen.MemberCount);
        Assert.Equal("Cafe Riche", seen.VenueName);
    }

    [Fact]
    public async Task Request_IsRejected_OnlyWhenEveryMemberSaysNo()
    {
        var host = await AddUserAsync("host");
        var friend = await AddUserAsync("friend");
        var newcomer = await AddUserAsync("newcomer");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        var first = await _service.RequestToJoinAsync(gathering.Id, friend.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(first.Id, host.Id);

        var request = await _service.RequestToJoinAsync(gathering.Id, newcomer.Id, new JoinGatheringRequest());
        await _service.RejectAsync(request.Id, host.Id);
        var result = await _service.RejectAsync(request.Id, friend.Id);

        Assert.Equal("rejected", result.Status);
        Assert.Contains((newcomer.Id, "JoinRequestResolved:rejected"), _notifier.Sent);
    }

    [Fact]
    public async Task RequestsToApprove_HidesOnesYouAlreadyRejected()
    {
        var host = await AddUserAsync("host");
        var friend = await AddUserAsync("friend");
        var newcomer = await AddUserAsync("newcomer");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        var first = await _service.RequestToJoinAsync(gathering.Id, friend.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(first.Id, host.Id);
        var request = await _service.RequestToJoinAsync(gathering.Id, newcomer.Id, new JoinGatheringRequest());

        await _service.RejectAsync(request.Id, host.Id);

        Assert.Empty((await _service.GetRequestsToApproveAsync(host.Id)).Requests);
        Assert.Single((await _service.GetRequestsToApproveAsync(friend.Id)).Requests);
    }

    [Fact]
    public async Task BlockedPeople_CantSeeOrJoin()
    {
        var host = await AddUserAsync("host");
        var blocked = await AddUserAsync("blocked");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        _db.Blocks.Add(new Block { Id = Guid.NewGuid(), BlockerId = host.Id, BlockedId = blocked.Id });
        await _db.SaveChangesAsync();

        var nearby = await _service.GetNearbyAsync(blocked.Id, 30.05, 31.24);

        Assert.Empty(nearby.Gatherings);
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _service.RequestToJoinAsync(gathering.Id, blocked.Id, new JoinGatheringRequest()));
    }

    [Fact]
    public async Task Nearby_LeavesOutGatheringsYoureAlreadyIn()
    {
        var host = await AddUserAsync("host");
        var stranger = await AddUserAsync("stranger");
        var gathering = await _service.CreateAsync(host.Id, Tonight());

        Assert.Empty((await _service.GetNearbyAsync(host.Id, 30.05, 31.24)).Gatherings);
        Assert.Contains((await _service.GetNearbyAsync(stranger.Id, 30.05, 31.24)).Gatherings, g => g.Id == gathering.Id);
    }

    [Fact]
    public async Task JoinRequest_ExpiresAfterFifteenMinutes()
    {
        var host = await AddUserAsync("host");
        var newcomer = await AddUserAsync("newcomer");
        var gathering = await _service.CreateAsync(host.Id, Tonight());

        var request = await _service.RequestToJoinAsync(gathering.Id, newcomer.Id, new JoinGatheringRequest());

        Assert.InRange(request.ExpiresAt - request.CreatedAt,
            TimeSpan.FromMinutes(14.9), TimeSpan.FromMinutes(15.1));
    }

    [Fact]
    public async Task ExpiredRequest_CantBeApproved_AndCanBeAskedAgain()
    {
        var host = await AddUserAsync("host");
        var newcomer = await AddUserAsync("newcomer");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        var request = await _service.RequestToJoinAsync(gathering.Id, newcomer.Id, new JoinGatheringRequest());

        var stored = await _db.JoinRequests.FindAsync(request.Id);
        stored!.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ApproveAsync(request.Id, host.Id));

        var again = await _service.RequestToJoinAsync(gathering.Id, newcomer.Id, new JoinGatheringRequest());
        Assert.Equal("pending", again.Status);
    }

    [Fact]
    public async Task Joining_WithdrawsOtherRequests_AndCancelsSoloGatherings_AtTheSameTime()
    {
        var hostA = await AddUserAsync("hostA");
        var hostB = await AddUserAsync("hostB");
        var player = await AddUserAsync("player");
        var a = await _service.CreateAsync(hostA.Id, Tonight());
        var b = await _service.CreateAsync(hostB.Id, Tonight());
        var own = await _service.CreateAsync(player.Id, Tonight());

        var toA = await _service.RequestToJoinAsync(a.Id, player.Id, new JoinGatheringRequest());
        var toB = await _service.RequestToJoinAsync(b.Id, player.Id, new JoinGatheringRequest());

        await _service.ApproveAsync(toA.Id, hostA.Id);

        Assert.Equal(JoinRequestStatus.Withdrawn, (await _db.JoinRequests.FindAsync(toB.Id))!.Status);
        Assert.Equal(GatheringStatus.Cancelled, (await _db.Gatherings.FindAsync(own.Id))!.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RequestToJoinAsync(b.Id, player.Id, new JoinGatheringRequest()));
    }

    [Fact]
    public async Task Gatherings_HaveNoSizeCap()
    {
        var host = await AddUserAsync("host");
        var gathering = await _service.CreateAsync(host.Id, Tonight());

        for (var i = 0; i < 12; i++)
        {
            var player = await AddUserAsync($"player{i}");
            var request = await _service.RequestToJoinAsync(gathering.Id, player.Id, new JoinGatheringRequest());
            await _service.ApproveAsync(request.Id, host.Id);
        }

        Assert.Equal(13, (await _service.GetAsync(gathering.Id, host.Id)).MemberCount);
    }

    [Fact]
    public async Task LastGuestLeaving_ReopensTheGathering()
    {
        var host = await AddUserAsync("host");
        var guest = await AddUserAsync("guest");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        var request = await _service.RequestToJoinAsync(gathering.Id, guest.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(request.Id, host.Id);

        await _service.LeaveAsync(gathering.Id, guest.Id);

        Assert.Equal("open", (await _service.GetAsync(gathering.Id, host.Id)).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.LeaveAsync(gathering.Id, host.Id));
    }

    [Fact]
    public async Task OnlyTheHost_CanEnd_AndPendingRequestsExpire()
    {
        var host = await AddUserAsync("host");
        var guest = await AddUserAsync("guest");
        var newcomer = await AddUserAsync("newcomer");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        var first = await _service.RequestToJoinAsync(gathering.Id, guest.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(first.Id, host.Id);
        var pending = await _service.RequestToJoinAsync(gathering.Id, newcomer.Id, new JoinGatheringRequest());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.EndAsync(gathering.Id, guest.Id));
        await _service.EndAsync(gathering.Id, host.Id);

        Assert.Equal("ended", (await _service.GetAsync(gathering.Id, guest.Id)).Status);
        Assert.Equal(JoinRequestStatus.Expired, (await _db.JoinRequests.FindAsync(pending.Id))!.Status);
    }

    [Fact]
    public async Task EndedGathering_SaysWhoYouAlreadyReviewed()
    {
        var host = await AddUserAsync("host");
        var guest = await AddUserAsync("guest");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        var request = await _service.RequestToJoinAsync(gathering.Id, guest.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(request.Id, host.Id);
        await _service.EndAsync(gathering.Id, host.Id);

        Assert.Empty((await _service.GetAsync(gathering.Id, host.Id)).ReviewedByMe);

        _db.Reviews.Add(new Review { Id = Guid.NewGuid(), GatheringId = gathering.Id, ReviewerId = host.Id, RevieweeId = guest.Id });
        await _db.SaveChangesAsync();

        Assert.Equal(new[] { guest.Id }, (await _service.GetAsync(gathering.Id, host.Id)).ReviewedByMe);
        Assert.Empty((await _service.GetAsync(gathering.Id, guest.Id)).ReviewedByMe);
    }

    [Fact]
    public async Task ExpireStale_EndsFinishedGatherings_AndExpiresRequests()
    {
        var host = await AddUserAsync("host");
        var newcomer = await AddUserAsync("newcomer");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        var request = await _service.RequestToJoinAsync(gathering.Id, newcomer.Id, new JoinGatheringRequest());

        var storedGathering = await _db.Gatherings.FindAsync(gathering.Id);
        storedGathering!.StartsAt = DateTime.UtcNow.AddHours(-3);
        storedGathering.EndsAt = DateTime.UtcNow.AddMinutes(-1);
        var storedRequest = await _db.JoinRequests.FindAsync(request.Id);
        storedRequest!.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        await _service.ExpireStaleAsync();

        Assert.Equal(GatheringStatus.Ended, storedGathering.Status);
        Assert.Equal(JoinRequestStatus.Expired, storedRequest.Status);
        Assert.Contains((newcomer.Id, "JoinRequestResolved:expired"), _notifier.Sent);
    }

    // =====================================================
    // BOARDS
    // =====================================================

    [Fact]
    public async Task Create_CountsTheHostsBoards()
    {
        var host = await AddUserAsync("host");

        var request = Tonight();
        request.BoardCount = 2;
        var gathering = await _service.CreateAsync(host.Id, request);

        Assert.Equal(2, gathering.BoardCount);
        Assert.Equal(2, gathering.Host.BoardCount);
        Assert.Equal(2, Assert.Single(gathering.Members).BoardCount);
        Assert.False(gathering.ShortOnBoards);
    }

    [Fact]
    public async Task PendingRequest_DoesNotCountTowardBoards_UntilApproved()
    {
        var host = await AddUserAsync("host");
        var guest = await AddUserAsync("guest");
        var gathering = await _service.CreateAsync(host.Id, Tonight());

        var request = await _service.RequestToJoinAsync(gathering.Id, guest.Id, new JoinGatheringRequest { BoardCount = 1 });

        Assert.Equal(1, request.Requester.BoardCount);
        Assert.Equal(0, (await _service.GetAsync(gathering.Id, host.Id)).BoardCount);

        await _service.ApproveAsync(request.Id, host.Id);

        var after = await _service.GetAsync(gathering.Id, host.Id);
        Assert.Equal(1, after.BoardCount);
        Assert.Equal(2, after.MemberCount);
        Assert.Equal(1, after.Members.Single(m => m.Id == guest.Id).BoardCount);
    }

    [Fact]
    public async Task Leaving_TakesYourBoardsWithYou()
    {
        var host = await AddUserAsync("host");
        var guest = await AddUserAsync("guest");
        var create = Tonight();
        create.BoardCount = 1;
        var gathering = await _service.CreateAsync(host.Id, create);
        var request = await _service.RequestToJoinAsync(gathering.Id, guest.Id, new JoinGatheringRequest { BoardCount = 2 });
        await _service.ApproveAsync(request.Id, host.Id);

        await _service.LeaveAsync(gathering.Id, guest.Id);

        Assert.Equal(1, (await _service.GetAsync(gathering.Id, host.Id)).BoardCount);
    }

    [Fact]
    public async Task UpdateMyBoards_ChangesTheTotal_AndTellsEveryone()
    {
        var host = await AddUserAsync("host");
        var guest = await AddUserAsync("guest");
        var waiting = await AddUserAsync("waiting");
        var create = Tonight();
        create.BoardCount = 1;
        var gathering = await _service.CreateAsync(host.Id, create);
        var request = await _service.RequestToJoinAsync(gathering.Id, guest.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(request.Id, host.Id);
        await _service.RequestToJoinAsync(gathering.Id, waiting.Id, new JoinGatheringRequest());
        _notifier.Sent.Clear();

        // The host forgot their board
        var updated = await _service.UpdateMyBoardsAsync(gathering.Id, host.Id, 0);

        Assert.Equal(0, updated.BoardCount);
        Assert.True(updated.ShortOnBoards);
        Assert.Contains((host.Id, "GatheringUpdated"), _notifier.Sent);
        Assert.Contains((guest.Id, "GatheringUpdated"), _notifier.Sent);
        Assert.Contains((waiting.Id, "GatheringUpdated"), _notifier.Sent);
    }

    [Fact]
    public async Task UpdateMyBoards_IsForMembersOnly()
    {
        var host = await AddUserAsync("host");
        var stranger = await AddUserAsync("stranger");
        var gathering = await _service.CreateAsync(host.Id, Tonight());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.UpdateMyBoardsAsync(gathering.Id, stranger.Id, 1));
    }

    [Fact]
    public async Task UpdateMyBoards_NotAfterTheGatheringIsOver()
    {
        var host = await AddUserAsync("host");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        await _service.EndAsync(gathering.Id, host.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.UpdateMyBoardsAsync(gathering.Id, host.Id, 1));
    }

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(2, 1, false)]
    [InlineData(3, 1, true)]
    [InlineData(4, 2, false)]
    [InlineData(5, 2, true)]
    public void ShortOnBoards_WhenPlayersOutnumberTwiceTheBoards(int players, int boards, bool expected) =>
        Assert.Equal(expected, Gathering.IsShortOnBoards(players, boards));

    [Fact]
    public async Task Nearby_WithHasBoards_ShowsOnlyGatheringsWithABoard()
    {
        var withBoard = await AddUserAsync("withBoard");
        var without = await AddUserAsync("without");
        var looking = await AddUserAsync("looking");

        var create = Tonight();
        create.BoardCount = 1;
        var boarded = await _service.CreateAsync(withBoard.Id, create);
        var bare = await _service.CreateAsync(without.Id, Tonight());

        var all = await _service.GetNearbyAsync(looking.Id, 30.05, 31.24);
        Assert.Equal(2, all.Count);

        var filtered = await _service.GetNearbyAsync(looking.Id, 30.05, 31.24, hasBoards: true);
        Assert.Equal(boarded.Id, Assert.Single(filtered.Gatherings).Id);
        Assert.DoesNotContain(filtered.Gatherings, g => g.Id == bare.Id);
    }

    [Fact]
    public async Task Nearby_WithHasBoards_FiltersBeforeTheLimit()
    {
        var looking = await AddUserAsync("looking");
        // The earliest gathering has no board; the later one does
        var early = await AddUserAsync("early");
        await _service.CreateAsync(early.Id, Tonight(startHour: 1));
        var late = await AddUserAsync("late");
        var create = Tonight(startHour: 3);
        create.BoardCount = 1;
        var boarded = await _service.CreateAsync(late.Id, create);

        var filtered = await _service.GetNearbyAsync(looking.Id, 30.05, 31.24, limit: 1, hasBoards: true);

        Assert.Equal(boarded.Id, Assert.Single(filtered.Gatherings).Id);
    }

    // ===== CHAT =====

    private async Task<(User Host, User Guest, GatheringDto Gathering)> GatheringWithGuestAsync()
    {
        var host = await AddUserAsync("host");
        var guest = await AddUserAsync("guest");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        var request = await _service.RequestToJoinAsync(gathering.Id, guest.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(request.Id, host.Id);
        return (host, guest, gathering);
    }

    private static SendGatheringMessageRequest Say(string body) => new() { Body = body };

    // =====================================================
    // STILL PLAYING?
    // =====================================================

    private async Task<Gathering> StartedHoursAgoAsync(GatheringDto gathering, double hours, double plannedHours = 2)
    {
        var stored = await _db.Gatherings.Include(g => g.Members).FirstAsync(g => g.Id == gathering.Id);
        var startedAt = DateTime.UtcNow.AddHours(-hours);
        stored.StartsAt = startedAt;
        stored.EndsAt = startedAt.AddHours(plannedHours);
        foreach (var member in stored.Members)
            member.JoinedAt = startedAt;
        await _db.SaveChangesAsync();
        return stored;
    }

    private async Task<(User Host, User Second, User Third, GatheringDto Gathering)> GatheringOfThreeAsync()
    {
        var (host, second, gathering) = await GatheringWithGuestAsync();
        var third = await AddUserAsync("third");
        var request = await _service.RequestToJoinAsync(gathering.Id, third.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(request.Id, host.Id);
        return (host, second, third, gathering);
    }

    [Fact]
    public async Task PastItsPlannedEnd_WithPlayersIn_StaysOpenUntilTheCheck()
    {
        var (host, _, gathering) = await GatheringWithGuestAsync();
        var stored = await StartedHoursAgoAsync(gathering, hours: 3);

        await _service.ExpireStaleAsync();

        Assert.Equal(GatheringStatus.Gathered, stored.Status);
        Assert.NotNull(stored.KeptOpenSince);
        Assert.Equal(stored.StartsAt.AddHours(6), stored.EndsAt);
        Assert.True((await _service.GetAsync(gathering.Id, host.Id)).KeptOpen);
    }

    [Fact]
    public async Task AfterSixHours_EveryMemberIsAskedOnce()
    {
        var (host, guest, gathering) = await GatheringWithGuestAsync();
        await StartedHoursAgoAsync(gathering, hours: 5.9);
        Assert.Equal(0, await _service.CheckStillPlayingAsync());

        await StartedHoursAgoAsync(gathering, hours: 6.1);
        Assert.Equal(1, await _service.CheckStillPlayingAsync());
        Assert.Equal(0, await _service.CheckStillPlayingAsync());

        var push = _push.Single(PushKind.StillPlayingCheck);
        Assert.Equal(new[] { host.Id, guest.Id }.OrderBy(x => x), push.UserIds.OrderBy(x => x));
        Assert.Contains((guest.Id, "StillPlayingCheck"), _notifier.Sent);
        Assert.True((await _service.GetAsync(gathering.Id, guest.Id)).AskedIfStillPlaying);
    }

    [Fact]
    public async Task SayingStillPlaying_ClearsTheQuestion_AndKeepsThemIn()
    {
        var (_, guest, gathering) = await GatheringWithGuestAsync();
        await StartedHoursAgoAsync(gathering, hours: 6.1);
        await _service.CheckStillPlayingAsync();

        await _service.AnswerStillPlayingAsync(gathering.Id, guest.Id, stillPlaying: true);

        var dto = await _service.GetAsync(gathering.Id, guest.Id);
        Assert.False(dto.AskedIfStillPlaying);
        Assert.Equal("gathered", dto.Status);
        Assert.Equal(2, dto.MemberCount);
    }

    [Fact]
    public async Task SayingDone_TakesThemOut_AndTheHostRoleMovesOn()
    {
        var (host, second, third, gathering) = await GatheringOfThreeAsync();
        await StartedHoursAgoAsync(gathering, hours: 6.1);
        await _service.CheckStillPlayingAsync();

        await _service.AnswerStillPlayingAsync(gathering.Id, host.Id, stillPlaying: false);

        var dto = await _service.GetAsync(gathering.Id, second.Id);
        Assert.Equal("gathered", dto.Status);
        Assert.DoesNotContain(dto.Members, m => m.Id == host.Id);
        Assert.Equal(2, dto.MemberCount);
        Assert.Equal(second.Id, dto.Host.Id);
        Assert.Contains((host.Id, "GatheringUpdated"), _notifier.Sent);
    }

    [Fact]
    public async Task WhenFewerThanTwoWouldBeLeftPlaying_TheGatheringEnds_WithEveryoneStillInIt()
    {
        var (host, guest, gathering) = await GatheringWithGuestAsync();
        await StartedHoursAgoAsync(gathering, hours: 6.1);
        await _service.CheckStillPlayingAsync();

        await _service.AnswerStillPlayingAsync(gathering.Id, guest.Id, stillPlaying: false);

        var dto = await _service.GetAsync(gathering.Id, host.Id);
        Assert.Equal("ended", dto.Status);
        Assert.Equal(2, dto.MemberCount);
        Assert.False(dto.AskedIfStillPlaying);
    }

    [Fact]
    public async Task NoAnswer_ClosesTheGathering_AfterTwoHours()
    {
        var (_, _, gathering) = await GatheringWithGuestAsync();
        var stored = await StartedHoursAgoAsync(gathering, hours: 6.1);
        await _service.CheckStillPlayingAsync();

        stored.StillPlayingAskedAt = DateTime.UtcNow.AddHours(-1.9);
        await _db.SaveChangesAsync();
        await _service.CheckStillPlayingAsync();
        Assert.Equal(GatheringStatus.Gathered, stored.Status);

        stored.StillPlayingAskedAt = DateTime.UtcNow.AddHours(-2.1);
        await _db.SaveChangesAsync();
        await _service.CheckStillPlayingAsync();
        Assert.Equal(GatheringStatus.Ended, stored.Status);
        Assert.Equal(2, stored.Members.Count);
    }

    [Fact]
    public async Task NoAnswer_KeepsThemIn_WhenTurnedOff()
    {
        var service = new GatheringService(_db, _notifier, _push, NullLogger<GatheringService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new StillPlayingOptions { RemoveUnansweredAfter = null }));
        var (_, _, gathering) = await GatheringWithGuestAsync();
        var stored = await StartedHoursAgoAsync(gathering, hours: 6.1);
        await service.CheckStillPlayingAsync();
        stored.StillPlayingAskedAt = DateTime.UtcNow.AddHours(-5);
        await _db.SaveChangesAsync();

        await service.CheckStillPlayingAsync();

        Assert.Equal(GatheringStatus.Gathered, stored.Status);
        Assert.Equal(2, stored.Members.Count);
    }

    [Fact]
    public async Task NoAnswer_TakesOnlyTheSilentOnesOut_WhenOthersPlayOn()
    {
        var service = _service;
        var (host, second, third, gathering) = await GatheringOfThreeAsync();
        var stored = await StartedHoursAgoAsync(gathering, hours: 6.1);
        await service.CheckStillPlayingAsync();
        await service.AnswerStillPlayingAsync(gathering.Id, host.Id, stillPlaying: true);
        await service.AnswerStillPlayingAsync(gathering.Id, second.Id, stillPlaying: true);
        stored.StillPlayingAskedAt = DateTime.UtcNow.AddHours(-2);
        foreach (var member in stored.Members)
            member.StillPlayingAt = member.StillPlayingAt?.AddHours(-1);
        await _db.SaveChangesAsync();

        await service.CheckStillPlayingAsync();

        Assert.Equal(GatheringStatus.Gathered, stored.Status);
        Assert.DoesNotContain(stored.Members, m => m.UserId == third.Id);
        Assert.Equal(2, stored.Members.Count);
    }

    [Fact]
    public async Task SomeoneWhoJoinsAfterTheCheck_IsNotAsked()
    {
        var (host, _, gathering) = await GatheringWithGuestAsync();
        await StartedHoursAgoAsync(gathering, hours: 6.1);
        await _service.CheckStillPlayingAsync();
        await _service.ExpireStaleAsync();

        var late = await AddUserAsync("late");
        var request = await _service.RequestToJoinAsync(gathering.Id, late.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(request.Id, host.Id);

        Assert.False((await _service.GetAsync(gathering.Id, late.Id)).AskedIfStillPlaying);
    }

    [Fact]
    public async Task Members_CanChat_AndEveryMemberIsNotified()
    {
        var (host, guest, gathering) = await GatheringWithGuestAsync();
        _notifier.Sent.Clear();

        var sent = await _service.SendMessageAsync(gathering.Id, guest.Id, Say("  On my way!  "));

        Assert.Equal("On my way!", sent.Body);
        Assert.Equal(0, sent.CreatedAt.Ticks % 10); // microseconds, as Postgres stores it
        Assert.Equal(guest.Id, sent.Sender.Id);
        Assert.Contains((host.Id, "GatheringMessageReceived:On my way!"), _notifier.Sent);
        Assert.Contains((guest.Id, "GatheringMessageReceived:On my way!"), _notifier.Sent);

        var page = await _service.GetMessagesAsync(gathering.Id, host.Id, before: null);
        Assert.Equal(new[] { "On my way!" }, page.Messages.Select(m => m.Body));
        Assert.True(page.CanSend);
        Assert.False(page.HasMore);
        Assert.Equal(sent.CreatedAt, (await _service.GetAsync(gathering.Id, host.Id)).LastMessageAt);
    }

    [Fact]
    public async Task NonMembers_CannotReadOrPost()
    {
        var (_, _, gathering) = await GatheringWithGuestAsync();
        var outsider = await AddUserAsync("outsider");

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _service.GetMessagesAsync(gathering.Id, outsider.Id, before: null));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _service.SendMessageAsync(gathering.Id, outsider.Id, Say("hi")));
        Assert.Null((await _service.GetAsync(gathering.Id, outsider.Id)).LastMessageAt);
    }

    [Fact]
    public async Task BlankMessages_AreRejected()
    {
        var (host, _, gathering) = await GatheringWithGuestAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.SendMessageAsync(gathering.Id, host.Id, Say("   ")));
    }

    [Fact]
    public async Task EndedGathering_ChatIsReadOnly()
    {
        var (host, guest, gathering) = await GatheringWithGuestAsync();
        await _service.SendMessageAsync(gathering.Id, guest.Id, Say("Good games"));
        await _service.EndAsync(gathering.Id, host.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.SendMessageAsync(gathering.Id, guest.Id, Say("One more?")));

        var page = await _service.GetMessagesAsync(gathering.Id, guest.Id, before: null);
        Assert.False(page.CanSend);
        Assert.Single(page.Messages);
    }

    [Fact]
    public async Task PastItsPlannedEnd_ChatStaysOpen_WhilePlayersAreIn()
    {
        var (_, guest, gathering) = await GatheringWithGuestAsync();
        var stored = await _db.Gatherings.FindAsync(gathering.Id);
        stored!.StartsAt = DateTime.UtcNow.AddHours(-3);
        stored.EndsAt = DateTime.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        var message = await _service.SendMessageAsync(gathering.Id, guest.Id, Say("Still here?"));
        Assert.Equal("Still here?", message.Body);
    }

    [Fact]
    public async Task Messages_ArePagedOldestFirst()
    {
        var (host, _, gathering) = await GatheringWithGuestAsync();
        var start = DateTime.UtcNow.AddMinutes(-10);
        for (var i = 0; i < 5; i++)
        {
            _db.GatheringMessages.Add(new GatheringMessage
            {
                Id = Guid.NewGuid(),
                GatheringId = gathering.Id,
                SenderId = host.Id,
                Body = $"m{i}",
                CreatedAt = start.AddMinutes(i)
            });
        }
        await _db.SaveChangesAsync();

        var latest = await _service.GetMessagesAsync(gathering.Id, host.Id, before: null, limit: 3);
        Assert.Equal(new[] { "m2", "m3", "m4" }, latest.Messages.Select(m => m.Body));
        Assert.True(latest.HasMore);

        var earlier = await _service.GetMessagesAsync(
            gathering.Id, host.Id, before: latest.Messages[0].CreatedAt, limit: 3);
        Assert.Equal(new[] { "m0", "m1" }, earlier.Messages.Select(m => m.Body));
        Assert.False(earlier.HasMore);
    }

    // ===== CHAT RECEIPTS =====

    private static UpdateChatReceiptRequest Receipt(DateTime? delivered = null, DateTime? read = null) =>
        new() { DeliveredUpTo = delivered, ReadUpTo = read };

    [Fact]
    public async Task Sending_MarksYourOwnMessageRead_ButNotOthers()
    {
        var (host, guest, gathering) = await GatheringWithGuestAsync();

        var sent = await _service.SendMessageAsync(gathering.Id, guest.Id, Say("hi"));

        Assert.Equal(sent.CreatedAt, (await _service.GetAsync(gathering.Id, guest.Id)).MyChatReadUpTo);
        Assert.Null((await _service.GetAsync(gathering.Id, host.Id)).MyChatReadUpTo);
    }

    [Fact]
    public async Task Receipts_MoveForward_ReadImpliesDelivered_AndOthersAreTold()
    {
        var (host, guest, gathering) = await GatheringWithGuestAsync();
        var first = await _service.SendMessageAsync(gathering.Id, guest.Id, Say("one"));
        var second = await _service.SendMessageAsync(gathering.Id, guest.Id, Say("two"));
        _notifier.Sent.Clear();

        await _service.UpdateChatReceiptAsync(gathering.Id, host.Id, Receipt(read: second.CreatedAt));
        Assert.Equal(new[] { (guest.Id, $"GatheringChatReceipt:{host.Id}") }, _notifier.Sent);

        // An older receipt arriving late changes nothing and tells no one
        _notifier.Sent.Clear();
        await _service.UpdateChatReceiptAsync(gathering.Id, host.Id, Receipt(delivered: first.CreatedAt, read: first.CreatedAt));
        Assert.Empty(_notifier.Sent);

        var receipts = (await _service.GetMessagesAsync(gathering.Id, guest.Id, before: null)).Receipts;
        var hosts = receipts.Single(r => r.Member.Id == host.Id);
        Assert.Equal(second.CreatedAt, hosts.ReadUpTo);
        Assert.Equal(second.CreatedAt, hosts.DeliveredUpTo);
        Assert.Equal(2, receipts.Count);
    }

    [Fact]
    public async Task Receipts_CannotRunAheadOfTheClock()
    {
        var (host, _, gathering) = await GatheringWithGuestAsync();

        await _service.UpdateChatReceiptAsync(gathering.Id, host.Id, Receipt(read: DateTime.UtcNow.AddDays(1)));

        Assert.True((await _service.GetAsync(gathering.Id, host.Id)).MyChatReadUpTo <= DateTime.UtcNow);
    }

    [Fact]
    public async Task NonMembers_CannotSendReceipts()
    {
        var (_, _, gathering) = await GatheringWithGuestAsync();
        var outsider = await AddUserAsync("outsider");

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _service.UpdateChatReceiptAsync(gathering.Id, outsider.Id, Receipt(read: DateTime.UtcNow)));
    }

    // =====================================================
    // PUSH NOTIFICATIONS
    // =====================================================

    [Fact]
    public async Task JoinRequest_PushesEveryMember()
    {
        var host = await AddUserAsync("host");
        var newcomer = await AddUserAsync("newcomer");
        var gathering = await _service.CreateAsync(host.Id, Tonight());

        var request = await _service.RequestToJoinAsync(gathering.Id, newcomer.Id, new JoinGatheringRequest());

        var push = _push.Single(PushKind.JoinRequest);
        Assert.Equal(new[] { host.Id }, push.UserIds);
        Assert.Equal("@newcomer", push.Args["name"]);
        Assert.Equal("Cafe Riche", push.Args["venue"]);
        Assert.Equal(request.Id.ToString(), push.Data["requestId"]);
        Assert.Equal(gathering.Id.ToString(), push.Data["gatheringId"]);
    }

    [Fact]
    public async Task Approval_PushesTheRequester_AndTheOtherMembers_ButNotTheApprover()
    {
        var host = await AddUserAsync("host");
        var friend = await AddUserAsync("friend");
        var newcomer = await AddUserAsync("newcomer");
        var gathering = await _service.CreateAsync(host.Id, Tonight());
        var first = await _service.RequestToJoinAsync(gathering.Id, friend.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(first.Id, host.Id);
        _push.Notices.Clear();

        var request = await _service.RequestToJoinAsync(gathering.Id, newcomer.Id, new JoinGatheringRequest());
        await _service.ApproveAsync(request.Id, friend.Id);

        Assert.Equal(new[] { newcomer.Id }, _push.Single(PushKind.JoinApproved).UserIds);
        var joined = _push.Single(PushKind.MemberJoined);
        Assert.Equal(new[] { host.Id }, joined.UserIds);
        Assert.Equal("@newcomer", joined.Args["name"]);
    }

    [Fact]
    public async Task ChatMessage_PushesEveryoneButTheSender_OneNoticePerChat()
    {
        var (host, guest, gathering) = await GatheringWithGuestAsync();
        _push.Notices.Clear();

        await _service.SendMessageAsync(gathering.Id, guest.Id, Say("On my way!"));

        var push = _push.Single(PushKind.ChatMessage);
        Assert.Equal(new[] { host.Id }, push.UserIds);
        Assert.Equal("On my way!", push.Args["text"]);
        Assert.Equal($"chat-{gathering.Id}", push.Tag);
    }

    [Fact]
    public async Task StartReminder_GoesOutOnce_ForGatheringsPlannedAhead()
    {
        var host = await AddUserAsync("host");
        var planned = await _service.CreateAsync(host.Id, Tonight(startHour: 3));
        var lastMinute = await _service.CreateAsync(host.Id, Tonight(startHour: 5));
        var later = await _service.CreateAsync(host.Id, Tonight(startHour: 8));

        // Planned hours ago, starting in 20 minutes
        var p = await _db.Gatherings.FindAsync(planned.Id);
        p!.CreatedAt = DateTime.UtcNow.AddHours(-3);
        p.StartsAt = DateTime.UtcNow.AddMinutes(20);
        // Made ten minutes before it starts
        var l = await _db.Gatherings.FindAsync(lastMinute.Id);
        l!.CreatedAt = DateTime.UtcNow.AddMinutes(-5);
        l.StartsAt = DateTime.UtcNow.AddMinutes(5);
        await _db.SaveChangesAsync();

        Assert.Equal(1, await _service.SendStartRemindersAsync());
        Assert.Equal(0, await _service.SendStartRemindersAsync());

        var push = _push.Single(PushKind.GatheringStartsSoon);
        Assert.Equal(planned.Id.ToString(), push.Data["gatheringId"]);
        Assert.Equal(new[] { host.Id }, push.UserIds);
        Assert.NotEqual(later.Id.ToString(), push.Data["gatheringId"]);
    }

    [Fact]
    public async Task Cancelling_PushesTheOtherMembers()
    {
        var (host, guest, gathering) = await GatheringWithGuestAsync();
        _push.Notices.Clear();

        await _service.CancelAsync(gathering.Id, host.Id);

        var push = _push.Single(PushKind.GatheringCancelled);
        Assert.Equal(new[] { guest.Id }, push.UserIds);
    }
}
