using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using ChessApp.Backend.Data;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Models;

namespace ChessApp.Backend.Services;

public interface IGatheringService
{
    Task<GatheringDto> CreateAsync(Guid hostId, CreateGatheringRequest request);

    Task<GatheringsResponse> GetNearbyAsync(
        Guid userId, double latitude, double longitude, int radiusKm = 10, int limit = 50, bool hasBoards = false);

    Task<GatheringsResponse> GetMineAsync(Guid userId);

    Task<GatheringDto> GetAsync(Guid gatheringId, Guid userId);

    Task<JoinRequestDto> RequestToJoinAsync(Guid gatheringId, Guid userId, JoinGatheringRequest request);

    Task<JoinRequestsResponse> GetRequestsToApproveAsync(Guid userId);

    Task<JoinRequestsResponse> GetMyRequestsAsync(Guid userId);

    Task<JoinRequestDto> ApproveAsync(Guid requestId, Guid userId);

    Task<JoinRequestDto> RejectAsync(Guid requestId, Guid userId);

    Task WithdrawAsync(Guid requestId, Guid userId);

    Task<GatheringDto> UpdateMyBoardsAsync(Guid gatheringId, Guid userId, int boardCount);

    Task LeaveAsync(Guid gatheringId, Guid userId);

    Task EndAsync(Guid gatheringId, Guid userId);

    Task CancelAsync(Guid gatheringId, Guid userId);

    /// <summary>
    /// Creates a gathering that starts now with two players already in it (a
    /// quick match), and drops both players' other plans for that time. Called
    /// by QuickMatchService, which has already checked blocks and beacons.
    /// </summary>
    Task<Gathering> CreateMatchedAsync(
        User host, int hostBoards, User guest, int guestBoards, string venueName, Point location, TimeSpan duration);

    /// <summary>A page of a gathering's chat, oldest first. Members only.</summary>
    Task<GatheringMessagesResponse> GetMessagesAsync(Guid gatheringId, Guid userId, DateTime? before, int limit = 50);

    /// <summary>Posts to a gathering's chat. Members only, while the gathering is active.</summary>
    Task<GatheringMessageDto> SendMessageAsync(Guid gatheringId, Guid userId, SendGatheringMessageRequest request);

    /// <summary>Moves your delivered/read receipts forward and tells the other members.</summary>
    Task UpdateChatReceiptAsync(Guid gatheringId, Guid userId, UpdateChatReceiptRequest request);

    /// <summary>
    /// A member's answer to "still playing?". Yes keeps them in; no takes them
    /// out, and ends the gathering once fewer than two would be left playing.
    /// </summary>
    Task AnswerStillPlayingAsync(Guid gatheringId, Guid userId, bool stillPlaying);

    /// <summary>
    /// Expires stale join requests, ends solo gatherings whose time window has
    /// passed, and keeps gatherings with players in them open past their planned end.
    /// </summary>
    Task<int> ExpireStaleAsync();

    /// <summary>
    /// Asks members of long-running gatherings whether they're still playing,
    /// and takes out members who didn't answer in time (StillPlayingOptions). Returns how many asked.
    /// </summary>
    Task<int> CheckStillPlayingAsync();

    /// <summary>Pushes a heads-up to members of gatherings that start soon. Returns how many.</summary>
    Task<int> SendStartRemindersAsync();
}

public class GatheringService : IGatheringService
{
    public static readonly TimeSpan JoinRequestLifetime = TimeSpan.FromMinutes(15);

    // Gatherings planned ahead get a heads-up push this long before they start
    public static readonly TimeSpan StartReminderLead = TimeSpan.FromMinutes(30);

    private readonly ApplicationDbContext _dbContext;
    private readonly IGatheringNotifier _notifier;
    private readonly IPushQueue _push;
    private readonly ILogger<GatheringService> _logger;
    private readonly StillPlayingOptions _stillPlaying;

    public GatheringService(
        ApplicationDbContext dbContext,
        IGatheringNotifier notifier,
        IPushQueue push,
        ILogger<GatheringService> logger,
        IOptions<StillPlayingOptions>? stillPlaying = null)
    {
        _dbContext = dbContext;
        _notifier = notifier;
        _push = push;
        _stillPlaying = stillPlaying?.Value ?? new StillPlayingOptions();
        _logger = logger;
    }

    public async Task<GatheringDto> CreateAsync(Guid hostId, CreateGatheringRequest request)
    {
        var host = await _dbContext.Users.FindAsync(hostId)
            ?? throw new KeyNotFoundException($"User {hostId} not found");

        var hostsOverlapping = await _dbContext.Gatherings.AnyAsync(g =>
            g.HostId == hostId &&
            (g.Status == GatheringStatus.Open || g.Status == GatheringStatus.Gathered) &&
            g.StartsAt < request.EndsAt && request.StartsAt < g.EndsAt);

        if (hostsOverlapping || await IsBusyAsync(hostId, request.StartsAt, request.EndsAt))
            throw new InvalidOperationException("You're already in a gathering at that time");

        var now = DateTime.UtcNow;
        var gathering = new Gathering
        {
            Id = Guid.NewGuid(),
            HostId = hostId,
            VenueName = request.VenueName.Trim(),
            Location = CreatePoint(request.Latitude, request.Longitude),
            StartsAt = request.StartsAt,
            EndsAt = request.EndsAt,
            Note = request.Note,
            Status = GatheringStatus.Open,
            CreatedAt = now,
            UpdatedAt = now
        };
        gathering.Members.Add(new GatheringMember
        {
            GatheringId = gathering.Id,
            UserId = hostId,
            JoinedAt = now,
            BoardCount = request.BoardCount
        });

        _dbContext.Gatherings.Add(gathering);
        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("Gathering {GatheringId} created by {HostId}", gathering.Id, hostId);

        return await GetAsync(gathering.Id, hostId);
    }

    public async Task<Gathering> CreateMatchedAsync(
        User host, int hostBoards, User guest, int guestBoards, string venueName, Point location, TimeSpan duration)
    {
        var now = DateTime.UtcNow;
        var endsAt = now + duration;

        if (await IsBusyAsync(host.Id, now, endsAt) || await IsBusyAsync(guest.Id, now, endsAt))
            throw new InvalidOperationException("One of you is already in a gathering at that time");

        var gathering = new Gathering
        {
            Id = Guid.NewGuid(),
            HostId = host.Id,
            Host = host,
            VenueName = venueName,
            Location = location,
            StartsAt = now,
            EndsAt = endsAt,
            Note = "Quick match",
            Status = GatheringStatus.Gathered,
            CreatedAt = now,
            UpdatedAt = now
        };
        gathering.Members.Add(new GatheringMember { GatheringId = gathering.Id, UserId = host.Id, User = host, JoinedAt = now, BoardCount = hostBoards });
        gathering.Members.Add(new GatheringMember { GatheringId = gathering.Id, UserId = guest.Id, User = guest, JoinedAt = now, BoardCount = guestBoards });
        _dbContext.Gatherings.Add(gathering);

        await ReleaseOverlappingPlansAsync(host.Id, gathering, now);
        await ReleaseOverlappingPlansAsync(guest.Id, gathering, now);

        // They're playing now, so they're no longer up for a game with anyone else
        var beaconsOff = TurnOffBeacons(new[] { host, guest });

        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("Quick match gathering {GatheringId} created for {HostId} and {GuestId}",
            gathering.Id, host.Id, guest.Id);

        await _notifier.BeaconsOffAsync(beaconsOff);

        return gathering;
    }

    public async Task<GatheringsResponse> GetNearbyAsync(
        Guid userId, double latitude, double longitude, int radiusKm = 10, int limit = 50, bool hasBoards = false)
    {
        var origin = CreatePoint(latitude, longitude);
        var radiusMeters = radiusKm * 1000.0;
        var now = DateTime.UtcNow;

        var gatherings = await ActiveGatherings(now)
            .Where(g => g.Location.Distance(origin) <= radiusMeters)
            // Filter before the limit so a filtered search still fills its page
            .Where(g => !hasBoards || g.Members.Any(m => m.BoardCount > 0))
            .OrderBy(g => g.StartsAt)
            .Take(limit)
            .ToListAsync();

        var blocked = await BlockedUserIdsAsync(userId);
        var myPending = await MyPendingRequestIdsAsync(userId);

        var response = new GatheringsResponse();
        foreach (var gathering in gatherings)
        {
            // Blocks work both ways: hide the gathering if anyone in it is blocked
            if (gathering.Members.Any(m => blocked.Contains(m.UserId)))
                continue;

            // Gatherings you're already in live under "mine", not "nearby"
            if (gathering.Members.Any(m => m.UserId == userId))
                continue;

            response.Gatherings.Add(MapToDto(gathering, userId, origin, myPending));
        }

        return response;
    }

    public async Task<GatheringsResponse> GetMineAsync(Guid userId)
    {
        var since = DateTime.UtcNow.AddDays(-7);

        var gatherings = await WithPeople(_dbContext.Gatherings)
            .Where(g => g.Members.Any(m => m.UserId == userId) &&
                        (g.Status == GatheringStatus.Open || g.Status == GatheringStatus.Gathered || g.EndsAt >= since))
            .OrderByDescending(g => g.StartsAt)
            .ToListAsync();

        var response = new GatheringsResponse();
        foreach (var gathering in gatherings)
            response.Gatherings.Add(MapToDto(gathering, userId, null, new Dictionary<Guid, Guid>()));

        return response;
    }

    public async Task<GatheringDto> GetAsync(Guid gatheringId, Guid userId)
    {
        var gathering = await WithPeople(_dbContext.Gatherings)
            .FirstOrDefaultAsync(g => g.Id == gatheringId)
            ?? throw new KeyNotFoundException($"Gathering {gatheringId} not found");

        var isMember = gathering.Members.Any(m => m.UserId == userId);
        if (!isMember)
        {
            var blocked = await BlockedUserIdsAsync(userId);
            if (gathering.Members.Any(m => blocked.Contains(m.UserId)))
                throw new KeyNotFoundException($"Gathering {gatheringId} not found");
        }

        var viewer = await _dbContext.Users.FindAsync(userId);
        var dto = MapToDto(gathering, userId, viewer?.Location, await MyPendingRequestIdsAsync(userId));
        if (isMember && gathering.Status == GatheringStatus.Ended)
        {
            dto.ReviewedByMe = await _dbContext.Reviews
                .Where(r => r.GatheringId == gatheringId && r.ReviewerId == userId)
                .Select(r => r.RevieweeId)
                .ToListAsync();
        }
        if (isMember)
        {
            dto.LastMessageAt = await _dbContext.GatheringMessages
                .Where(m => m.GatheringId == gatheringId)
                .MaxAsync(m => (DateTime?)m.CreatedAt);
            dto.MyChatReadUpTo = gathering.Members.First(m => m.UserId == userId).ChatReadUpTo;
        }
        return dto;
    }

    public async Task<JoinRequestDto> RequestToJoinAsync(Guid gatheringId, Guid userId, JoinGatheringRequest request)
    {
        var now = DateTime.UtcNow;
        var gathering = await _dbContext.Gatherings
            .Include(g => g.Members)
            .FirstOrDefaultAsync(g => g.Id == gatheringId)
            ?? throw new KeyNotFoundException($"Gathering {gatheringId} not found");

        var requester = await _dbContext.Users.FindAsync(userId)
            ?? throw new KeyNotFoundException($"User {userId} not found");

        if (!gathering.IsActive || gathering.EndsAt <= now)
            throw new InvalidOperationException("This gathering is no longer taking new people");

        if (gathering.Members.Any(m => m.UserId == userId))
            throw new InvalidOperationException("You're already in this gathering");

        // Anyone in the gathering who has a block either way with the requester
        // means no join. Same message as a missing gathering, so it reveals nothing.
        var blocked = await BlockedUserIdsAsync(userId);
        if (gathering.Members.Any(m => blocked.Contains(m.UserId)))
            throw new KeyNotFoundException($"Gathering {gatheringId} not found");

        var previous = await _dbContext.JoinRequests
            .Where(r => r.GatheringId == gatheringId && r.RequesterId == userId && r.Status == JoinRequestStatus.Pending)
            .ToListAsync();
        if (previous.Any(r => r.ExpiresAt > now))
            throw new InvalidOperationException("You already asked to join this gathering");

        // Expire a lapsed request now rather than waiting for the worker, so the
        // one-pending-request-per-person index lets the new one in
        if (previous.Count > 0)
        {
            foreach (var lapsed in previous)
                lapsed.Status = JoinRequestStatus.Expired;
            await _dbContext.SaveChangesAsync();
        }

        if (await IsBusyAsync(userId, gathering.StartsAt, gathering.EndsAt))
            throw new InvalidOperationException("You're already in a gathering at that time");

        var joinRequest = new JoinRequest
        {
            Id = Guid.NewGuid(),
            GatheringId = gatheringId,
            RequesterId = userId,
            Message = request.Message,
            BoardCount = request.BoardCount,
            Status = JoinRequestStatus.Pending,
            ExpiresAt = Min(now + JoinRequestLifetime, gathering.EndsAt),
            CreatedAt = now
        };

        _dbContext.JoinRequests.Add(joinRequest);
        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("User {UserId} asked to join gathering {GatheringId}", userId, gatheringId);

        joinRequest.Requester = requester;
        var dto = MapToDto(joinRequest);

        await _notifier.JoinRequestReceivedAsync(
            gathering.Members.Select(m => m.UserId),
            new JoinRequestReceivedPayload
            {
                RequestId = joinRequest.Id,
                GatheringId = gatheringId,
                Requester = dto.Requester,
                Message = joinRequest.Message
            });

        _push.Enqueue(new PushNotice(
            gathering.Members.Select(m => m.UserId).ToList(),
            PushKind.JoinRequest,
            new Dictionary<string, string>
            {
                ["name"] = PushTexts.NameOf(requester),
                ["venue"] = gathering.VenueName
            },
            new Dictionary<string, string>
            {
                ["type"] = "join_request",
                ["gatheringId"] = gatheringId.ToString(),
                ["requestId"] = joinRequest.Id.ToString()
            }));

        return dto;
    }

    public async Task<JoinRequestsResponse> GetRequestsToApproveAsync(Guid userId)
    {
        var now = DateTime.UtcNow;

        var requests = await _dbContext.JoinRequests
            .Include(r => r.Requester)
            .Where(r =>
                r.Status == JoinRequestStatus.Pending &&
                r.ExpiresAt > now &&
                r.Gathering.Members.Any(m => m.UserId == userId) &&
                !r.Rejections.Any(x => x.UserId == userId))
            .OrderBy(r => r.CreatedAt)
            .ToListAsync();

        var response = new JoinRequestsResponse();
        foreach (var request in requests)
            response.Requests.Add(MapToDto(request));

        return response;
    }

    public async Task<JoinRequestsResponse> GetMyRequestsAsync(Guid userId)
    {
        var since = DateTime.UtcNow.AddDays(-1);

        var requests = await _dbContext.JoinRequests
            .Include(r => r.Requester)
            .Where(r => r.RequesterId == userId && r.CreatedAt >= since)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync();

        var response = new JoinRequestsResponse();
        foreach (var request in requests)
            response.Requests.Add(MapToDto(request));

        return response;
    }

    public async Task<JoinRequestDto> ApproveAsync(Guid requestId, Guid userId)
    {
        var joinRequest = await LoadPendingRequestForMemberAsync(requestId, userId);
        var gathering = joinRequest.Gathering;
        var requesterId = joinRequest.RequesterId;
        var now = DateTime.UtcNow;

        // They may have joined another gathering at the same time since asking
        if (await IsBusyAsync(requesterId, gathering.StartsAt, gathering.EndsAt))
        {
            joinRequest.Status = JoinRequestStatus.Withdrawn;
            joinRequest.RespondedAt = now;
            await _dbContext.SaveChangesAsync();
            throw new InvalidOperationException("They've already joined another gathering at that time");
        }

        joinRequest.Status = JoinRequestStatus.Approved;
        joinRequest.ApprovedById = userId;
        joinRequest.RespondedAt = now;

        gathering.Members.Add(new GatheringMember
        {
            GatheringId = gathering.Id,
            UserId = requesterId,
            JoinedAt = now,
            BoardCount = joinRequest.BoardCount
        });
        gathering.Status = GatheringStatus.Gathered;
        gathering.UpdatedAt = now;

        // One gathering at a time: drop the requester's other plans that overlap this one
        await ReleaseOverlappingPlansAsync(requesterId, gathering, now);

        // Once it's under way with people in it, its members aren't looking for a game anymore
        var beaconsOff = new List<Guid>();
        if (gathering.StartsAt <= now)
        {
            var memberIds = gathering.Members.Select(m => m.UserId).ToList();
            var members = await _dbContext.Users.Where(u => memberIds.Contains(u.Id)).ToListAsync();
            beaconsOff = TurnOffBeacons(members);
        }

        await _dbContext.SaveChangesAsync();

        await _notifier.BeaconsOffAsync(beaconsOff);

        _logger.LogInformation("Join request {RequestId} approved by {UserId}", requestId, userId);

        await _notifier.JoinRequestResolvedAsync(requesterId, new JoinRequestResolvedPayload
        {
            RequestId = requestId,
            GatheringId = gathering.Id,
            Status = FormatStatus(joinRequest.Status)
        });
        await NotifyGatheringUpdatedAsync(gathering);

        var gatheringData = new Dictionary<string, string>
        {
            ["type"] = "join_approved",
            ["gatheringId"] = gathering.Id.ToString()
        };
        _push.Enqueue(new PushNotice(
            new[] { requesterId },
            PushKind.JoinApproved,
            new Dictionary<string, string> { ["venue"] = gathering.VenueName },
            gatheringData));
        // The member who approved already knows
        _push.Enqueue(new PushNotice(
            gathering.Members.Select(m => m.UserId).Where(id => id != requesterId && id != userId).ToList(),
            PushKind.MemberJoined,
            new Dictionary<string, string>
            {
                ["name"] = PushTexts.NameOf(joinRequest.Requester),
                ["venue"] = gathering.VenueName
            },
            new Dictionary<string, string>(gatheringData) { ["type"] = "member_joined" }));

        return MapToDto(joinRequest);
    }

    public async Task<JoinRequestDto> RejectAsync(Guid requestId, Guid userId)
    {
        var joinRequest = await LoadPendingRequestForMemberAsync(requestId, userId);
        var gathering = joinRequest.Gathering;

        if (!joinRequest.Rejections.Any(x => x.UserId == userId))
        {
            joinRequest.Rejections.Add(new JoinRequestRejection
            {
                JoinRequestId = requestId,
                UserId = userId,
                CreatedAt = DateTime.UtcNow
            });
        }

        // One approval is enough to get in, so it's only declined once everyone says no
        var memberIds = gathering.Members.Select(m => m.UserId).ToHashSet();
        var everyoneSaidNo = memberIds.All(id => joinRequest.Rejections.Any(x => x.UserId == id));
        if (everyoneSaidNo)
        {
            joinRequest.Status = JoinRequestStatus.Rejected;
            joinRequest.RespondedAt = DateTime.UtcNow;
        }

        await _dbContext.SaveChangesAsync();

        if (everyoneSaidNo)
        {
            await _notifier.JoinRequestResolvedAsync(joinRequest.RequesterId, new JoinRequestResolvedPayload
            {
                RequestId = requestId,
                GatheringId = gathering.Id,
                Status = FormatStatus(joinRequest.Status)
            });
        }

        return MapToDto(joinRequest);
    }

    public async Task WithdrawAsync(Guid requestId, Guid userId)
    {
        var joinRequest = await _dbContext.JoinRequests.FindAsync(requestId)
            ?? throw new KeyNotFoundException($"Join request {requestId} not found");

        if (joinRequest.RequesterId != userId)
            throw new UnauthorizedAccessException("Only the person who asked can withdraw a request");

        if (joinRequest.Status != JoinRequestStatus.Pending)
            throw new InvalidOperationException("This request is no longer pending");

        joinRequest.Status = JoinRequestStatus.Withdrawn;
        joinRequest.RespondedAt = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync();
    }

    public async Task<GatheringDto> UpdateMyBoardsAsync(Guid gatheringId, Guid userId, int boardCount)
    {
        var gathering = await LoadGatheringAsync(gatheringId);

        var member = gathering.Members.FirstOrDefault(m => m.UserId == userId)
            ?? throw new InvalidOperationException("You're not in this gathering");

        if (!gathering.IsActive)
            throw new InvalidOperationException("This gathering is already over");

        if (member.BoardCount != boardCount)
        {
            member.BoardCount = boardCount;
            gathering.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();
            await NotifyGatheringUpdatedAsync(gathering);
        }

        return await GetAsync(gatheringId, userId);
    }

    public async Task LeaveAsync(Guid gatheringId, Guid userId)
    {
        var gathering = await LoadGatheringAsync(gatheringId);

        if (gathering.HostId == userId)
            throw new InvalidOperationException("The host can end or cancel the gathering instead of leaving");

        var member = gathering.Members.FirstOrDefault(m => m.UserId == userId)
            ?? throw new InvalidOperationException("You're not in this gathering");

        if (!gathering.IsActive)
            throw new InvalidOperationException("This gathering is already over");

        gathering.Members.Remove(member);
        if (gathering.Members.Count <= 1)
            gathering.Status = GatheringStatus.Open;
        gathering.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync();
        await NotifyGatheringUpdatedAsync(gathering);
    }

    public Task EndAsync(Guid gatheringId, Guid userId) =>
        (Task)CloseAsync(gatheringId, userId, GatheringStatus.Ended, JoinRequestStatus.Expired);

    public async Task CancelAsync(Guid gatheringId, Guid userId)
    {
        var gathering = await CloseAsync(gatheringId, userId, GatheringStatus.Cancelled, JoinRequestStatus.Withdrawn);

        // Anyone planning to turn up needs to know it's off
        _push.Enqueue(new PushNotice(
            gathering.Members.Select(m => m.UserId).Where(id => id != userId).ToList(),
            PushKind.GatheringCancelled,
            new Dictionary<string, string> { ["venue"] = gathering.VenueName },
            new Dictionary<string, string>
            {
                ["type"] = "gathering_cancelled",
                ["gatheringId"] = gathering.Id.ToString()
            }));
    }

    public async Task<int> ExpireStaleAsync()
    {
        var now = DateTime.UtcNow;

        var staleRequests = await _dbContext.JoinRequests
            .Where(r => r.Status == JoinRequestStatus.Pending && r.ExpiresAt <= now)
            .ToListAsync();
        foreach (var request in staleRequests)
            request.Status = JoinRequestStatus.Expired;

        var pastPlannedEnd = await _dbContext.Gatherings
            .Include(g => g.Members)
            .Where(g => (g.Status == GatheringStatus.Open || g.Status == GatheringStatus.Gathered) && g.EndsAt <= now)
            .ToListAsync();
        var finished = new List<Gathering>();
        foreach (var gathering in pastPlannedEnd)
        {
            if (gathering.Status == GatheringStatus.Gathered && gathering.Members.Count >= 2)
            {
                // People are (probably) still playing: keep it open until the
                // next "still playing?" check, which decides when it ends
                gathering.KeptOpenSince ??= now;
                gathering.EndsAt = Later(NextStillPlayingCheck(gathering), now + TimeSpan.FromMinutes(5));
                gathering.UpdatedAt = now;
                continue;
            }

            // Nobody joined (or everyone else left): nothing to keep open
            gathering.Status = GatheringStatus.Ended;
            gathering.EndedAt = gathering.EndsAt;
            gathering.UpdatedAt = now;
            finished.Add(gathering);
        }

        await _dbContext.SaveChangesAsync();

        foreach (var request in staleRequests)
        {
            await _notifier.JoinRequestResolvedAsync(request.RequesterId, new JoinRequestResolvedPayload
            {
                RequestId = request.Id,
                GatheringId = request.GatheringId,
                Status = FormatStatus(request.Status)
            });
        }

        return staleRequests.Count + finished.Count;
    }

    public async Task<int> SendStartRemindersAsync()
    {
        var now = DateTime.UtcNow;
        var soon = now + StartReminderLead;

        // Only gatherings planned well ahead: a quick match or one made a few
        // minutes before it starts needs no reminder
        var starting = await _dbContext.Gatherings
            .Include(g => g.Members)
            .Where(g =>
                (g.Status == GatheringStatus.Open || g.Status == GatheringStatus.Gathered) &&
                g.StartReminderSentAt == null &&
                g.StartsAt > now &&
                g.StartsAt <= soon &&
                g.CreatedAt <= g.StartsAt - StartReminderLead)
            .ToListAsync();
        if (starting.Count == 0)
            return 0;

        foreach (var gathering in starting)
            gathering.StartReminderSentAt = now;
        await _dbContext.SaveChangesAsync();

        foreach (var gathering in starting)
        {
            _push.Enqueue(new PushNotice(
                gathering.Members.Select(m => m.UserId).ToList(),
                PushKind.GatheringStartsSoon,
                new Dictionary<string, string> { ["venue"] = gathering.VenueName },
                new Dictionary<string, string>
                {
                    ["type"] = "starts_soon",
                    ["gatheringId"] = gathering.Id.ToString()
                }));
        }
        return starting.Count;
    }

    // =====================================================
    // STILL PLAYING?
    // =====================================================

    public async Task<int> CheckStillPlayingAsync()
    {
        var now = DateTime.UtcNow;
        var dueBefore = now - _stillPlaying.CheckEvery;

        // Members who didn't answer the last check count as done once their time to answer is up
        if (_stillPlaying.RemoveUnansweredAfter is { } grace)
        {
            var answerBy = now - grace;
            var waiting = await _dbContext.Gatherings
                .Include(g => g.Members)
                .Where(g => g.Status == GatheringStatus.Gathered &&
                            g.StillPlayingAskedAt != null && g.StillPlayingAskedAt <= answerBy &&
                            g.Members.Any(m => (m.StillPlayingAt ?? m.JoinedAt) < g.StillPlayingAskedAt))
                .ToListAsync();
            foreach (var gathering in waiting)
            {
                var silent = gathering.Members.Where(m => !HasAnsweredLatestCheck(gathering, m)).ToList();
                await TakeOutOfGatheringAsync(gathering, silent, now);
            }
        }

        var due = await _dbContext.Gatherings
            .Include(g => g.Members)
            .Where(g => g.Status == GatheringStatus.Gathered &&
                        (g.StillPlayingAskedAt ?? g.StartsAt) <= dueBefore)
            .ToListAsync();
        if (due.Count == 0)
            return 0;

        foreach (var gathering in due)
        {
            gathering.StillPlayingAskedAt = now;
            gathering.UpdatedAt = now;
        }
        await _dbContext.SaveChangesAsync();

        foreach (var gathering in due)
        {
            var memberIds = gathering.Members.Select(m => m.UserId).ToList();
            await _notifier.StillPlayingCheckAsync(memberIds, new StillPlayingCheckPayload
            {
                GatheringId = gathering.Id,
                VenueName = gathering.VenueName,
                AskedAt = now
            });
            _push.Enqueue(new PushNotice(
                memberIds,
                PushKind.StillPlayingCheck,
                new Dictionary<string, string> { ["venue"] = gathering.VenueName },
                new Dictionary<string, string>
                {
                    ["type"] = "still_playing",
                    ["gatheringId"] = gathering.Id.ToString()
                }));
        }

        _logger.LogInformation("Asked {Count} gatherings whether they're still playing", due.Count);
        return due.Count;
    }

    public async Task AnswerStillPlayingAsync(Guid gatheringId, Guid userId, bool stillPlaying)
    {
        var gathering = await LoadGatheringAsync(gatheringId);

        var member = gathering.Members.FirstOrDefault(m => m.UserId == userId)
            ?? throw new InvalidOperationException("You're not in this gathering");

        if (!gathering.IsActive)
            throw new InvalidOperationException("This gathering is already over");

        var now = DateTime.UtcNow;
        if (stillPlaying)
        {
            member.StillPlayingAt = now;
            gathering.UpdatedAt = now;
            await _dbContext.SaveChangesAsync();
            await NotifyGatheringUpdatedAsync(gathering);
            return;
        }

        await TakeOutOfGatheringAsync(gathering, new[] { member }, now);
    }

    /// <summary>
    /// Takes members who stopped playing out of a gathering. If that would
    /// leave fewer than two people playing, the gathering ends instead, with
    /// everyone still in it so they can review each other.
    /// </summary>
    private async Task TakeOutOfGatheringAsync(Gathering gathering, IReadOnlyCollection<GatheringMember> done, DateTime now)
    {
        if (done.Count == 0)
            return;

        if (gathering.Members.Count - done.Count < 2)
        {
            gathering.Status = GatheringStatus.Ended;
            gathering.EndedAt = now;
            gathering.UpdatedAt = now;

            var pending = await _dbContext.JoinRequests
                .Where(r => r.GatheringId == gathering.Id && r.Status == JoinRequestStatus.Pending)
                .ToListAsync();
            foreach (var request in pending)
            {
                request.Status = JoinRequestStatus.Expired;
                request.RespondedAt = now;
            }

            await _dbContext.SaveChangesAsync();
            _logger.LogInformation("Gathering {GatheringId} ended: players are done", gathering.Id);
            await NotifyGatheringUpdatedAsync(gathering);
            return;
        }

        var leaving = done.Select(m => m.UserId).ToHashSet();
        foreach (var member in done)
            gathering.Members.Remove(member);

        // The host went home: the longest-standing player left takes over
        if (leaving.Contains(gathering.HostId))
            gathering.HostId = gathering.Members.OrderBy(m => m.JoinedAt).First().UserId;

        gathering.UpdatedAt = now;
        await _dbContext.SaveChangesAsync();

        // Those who left still hear that it changed, so their screens drop it
        await _notifier.GatheringUpdatedAsync(leaving, new GatheringUpdatedPayload
        {
            GatheringId = gathering.Id,
            Status = FormatStatus(gathering.Status),
            MemberCount = gathering.Members.Count,
            BoardCount = gathering.BoardCount,
            ShortOnBoards = Gathering.IsShortOnBoards(gathering.Members.Count, gathering.BoardCount)
        });
        await NotifyGatheringUpdatedAsync(gathering);
    }

    private DateTime NextStillPlayingCheck(Gathering gathering) =>
        (gathering.StillPlayingAskedAt ?? gathering.StartsAt) + _stillPlaying.CheckEvery;

    private static bool HasAnsweredLatestCheck(Gathering gathering, GatheringMember member) =>
        gathering.StillPlayingAskedAt == null ||
        (member.StillPlayingAt ?? member.JoinedAt) >= gathering.StillPlayingAskedAt;

    // =====================================================
    // CHAT
    // =====================================================

    public async Task<GatheringMessagesResponse> GetMessagesAsync(Guid gatheringId, Guid userId, DateTime? before, int limit = 50)
    {
        var gathering = await LoadGatheringForMemberAsync(gatheringId, userId);

        var query = _dbContext.GatheringMessages
            .Include(m => m.Sender)
            .Where(m => m.GatheringId == gatheringId);
        if (before.HasValue)
            query = query.Where(m => m.CreatedAt < before.Value);

        // One extra row tells whether there are older messages
        var page = await query
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Take(limit + 1)
            .ToListAsync();

        var hasMore = page.Count > limit;
        return new GatheringMessagesResponse
        {
            Messages = page.Take(limit).Reverse().Select(MapToDto).ToList(),
            HasMore = hasMore,
            CanSend = CanChat(gathering, DateTime.UtcNow),
            Receipts = gathering.Members
                .OrderBy(m => m.JoinedAt)
                .Select(m => new ChatReceiptDto
                {
                    Member = MapToPerson(m.User, m.BoardCount),
                    DeliveredUpTo = m.ChatDeliveredUpTo,
                    ReadUpTo = m.ChatReadUpTo
                })
                .ToList()
        };
    }

    public async Task<GatheringMessageDto> SendMessageAsync(Guid gatheringId, Guid userId, SendGatheringMessageRequest request)
    {
        var gathering = await LoadGatheringForMemberAsync(gatheringId, userId);

        var body = request.Body?.Trim();
        if (string.IsNullOrEmpty(body))
            throw new InvalidOperationException("Write a message first");

        if (!CanChat(gathering, DateTime.UtcNow))
            throw new InvalidOperationException("This gathering is over, so its chat is closed");

        var message = new GatheringMessage
        {
            Id = Guid.NewGuid(),
            GatheringId = gatheringId,
            SenderId = userId,
            Body = body,
            // Postgres keeps microseconds; trim to that now so the time sent back
            // and pushed to members matches what's stored, since clients pass it
            // back as a paging cursor and as a receipt
            CreatedAt = ToMicroseconds(DateTime.UtcNow)
        };
        _dbContext.GatheringMessages.Add(message);

        // You've seen what you sent, so it never counts as unread for you
        var sender = gathering.Members.First(m => m.UserId == userId);
        sender.ChatDeliveredUpTo = Later(sender.ChatDeliveredUpTo, message.CreatedAt);
        sender.ChatReadUpTo = Later(sender.ChatReadUpTo, message.CreatedAt);
        await _dbContext.SaveChangesAsync();

        message.Sender = sender.User;
        var dto = MapToDto(message);

        // Everyone in it, the sender included, so their other devices see it too
        await _notifier.GatheringMessageReceivedAsync(
            gathering.Members.Select(m => m.UserId),
            new GatheringMessageReceivedPayload { Message = dto });

        _push.Enqueue(new PushNotice(
            gathering.Members.Select(m => m.UserId).Where(id => id != userId).ToList(),
            PushKind.ChatMessage,
            new Dictionary<string, string>
            {
                ["name"] = PushTexts.NameOf(sender.User),
                ["venue"] = gathering.VenueName,
                ["text"] = PushTexts.Preview(body)
            },
            new Dictionary<string, string>
            {
                ["type"] = "chat_message",
                ["gatheringId"] = gatheringId.ToString()
            })
        {
            // One notice per chat, showing the latest message
            Tag = $"chat-{gatheringId}"
        });

        return dto;
    }

    public async Task UpdateChatReceiptAsync(Guid gatheringId, Guid userId, UpdateChatReceiptRequest request)
    {
        var gathering = await LoadGatheringForMemberAsync(gatheringId, userId);
        var member = gathering.Members.First(m => m.UserId == userId);

        // A receipt can't be ahead of the clock (it would mark future messages read)
        var now = DateTime.UtcNow;
        DateTime? Clamp(DateTime? at) => at.HasValue ? Min(at.Value.ToUniversalTime(), now) : null;
        var read = Clamp(request.ReadUpTo);
        var delivered = Clamp(request.DeliveredUpTo);
        if (read.HasValue)
            delivered = Later(delivered, read.Value);

        var newDelivered = delivered.HasValue ? Later(member.ChatDeliveredUpTo, delivered.Value) : member.ChatDeliveredUpTo;
        var newRead = read.HasValue ? Later(member.ChatReadUpTo, read.Value) : member.ChatReadUpTo;
        if (newDelivered == member.ChatDeliveredUpTo && newRead == member.ChatReadUpTo)
            return;

        member.ChatDeliveredUpTo = newDelivered;
        member.ChatReadUpTo = newRead;
        await _dbContext.SaveChangesAsync();

        await _notifier.GatheringChatReceiptAsync(
            gathering.Members.Where(m => m.UserId != userId).Select(m => m.UserId),
            new GatheringChatReceiptPayload
            {
                GatheringId = gatheringId,
                UserId = userId,
                DeliveredUpTo = newDelivered,
                ReadUpTo = newRead
            });
    }

    // =====================================================
    // HELPERS
    // =====================================================

    private async Task<Gathering> CloseAsync(Guid gatheringId, Guid userId, GatheringStatus status, JoinRequestStatus pendingRequestsBecome)
    {
        var gathering = await LoadGatheringAsync(gatheringId);

        if (gathering.HostId != userId)
            throw new UnauthorizedAccessException("Only the host can do this");

        if (!gathering.IsActive)
            throw new InvalidOperationException("This gathering is already over");

        var now = DateTime.UtcNow;
        gathering.Status = status;
        gathering.EndedAt = now;
        gathering.UpdatedAt = now;

        var pending = await _dbContext.JoinRequests
            .Where(r => r.GatheringId == gatheringId && r.Status == JoinRequestStatus.Pending)
            .ToListAsync();
        foreach (var request in pending)
        {
            request.Status = pendingRequestsBecome;
            request.RespondedAt = now;
        }

        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("Gathering {GatheringId} {Status} by host", gatheringId, status);

        await NotifyGatheringUpdatedAsync(gathering);
        return gathering;
    }

    private async Task<Gathering> LoadGatheringAsync(Guid gatheringId) =>
        await _dbContext.Gatherings
            .Include(g => g.Members)
            .FirstOrDefaultAsync(g => g.Id == gatheringId)
        ?? throw new KeyNotFoundException($"Gathering {gatheringId} not found");

    // Non-members get a 404 rather than a 403, so the chat doesn't confirm a gathering exists
    private async Task<Gathering> LoadGatheringForMemberAsync(Guid gatheringId, Guid userId)
    {
        var gathering = await _dbContext.Gatherings
            .Include(g => g.Members)
            .ThenInclude(m => m.User)
            .FirstOrDefaultAsync(g => g.Id == gatheringId);

        if (gathering == null || !gathering.Members.Any(m => m.UserId == userId))
            throw new KeyNotFoundException($"Gathering {gatheringId} not found");

        return gathering;
    }

    // The worker ends solo gatherings once their window passes, but it runs
    // periodically, so check the window too. Ones with players in them stay
    // open past their planned end, so their chat does too.
    private static bool CanChat(Gathering gathering, DateTime now) =>
        gathering.IsActive && (gathering.EndsAt > now || gathering.Status == GatheringStatus.Gathered);

    private async Task<JoinRequest> LoadPendingRequestForMemberAsync(Guid requestId, Guid userId)
    {
        var joinRequest = await _dbContext.JoinRequests
            .Include(r => r.Requester)
            .Include(r => r.Rejections)
            .Include(r => r.Gathering)
            .ThenInclude(g => g.Members)
            .FirstOrDefaultAsync(r => r.Id == requestId)
            ?? throw new KeyNotFoundException($"Join request {requestId} not found");

        if (!joinRequest.Gathering.Members.Any(m => m.UserId == userId))
            throw new UnauthorizedAccessException("Only people in the gathering can answer this request");

        if (joinRequest.Status != JoinRequestStatus.Pending)
            throw new InvalidOperationException("This request is no longer pending");

        if (joinRequest.ExpiresAt <= DateTime.UtcNow)
        {
            joinRequest.Status = JoinRequestStatus.Expired;
            await _dbContext.SaveChangesAsync();
            throw new InvalidOperationException("This request has expired");
        }

        if (!joinRequest.Gathering.IsActive)
            throw new InvalidOperationException("This gathering is already over");

        return joinRequest;
    }

    /// <summary>
    /// Whether the user is already in an active gathering whose time window overlaps the given one.
    /// </summary>
    private Task<bool> IsBusyAsync(Guid userId, DateTime startsAt, DateTime endsAt) =>
        _dbContext.GatheringMembers.AnyAsync(m =>
            m.UserId == userId &&
            (m.Gathering.Status == GatheringStatus.Open || m.Gathering.Status == GatheringStatus.Gathered) &&
            m.Gathering.StartsAt < endsAt && startsAt < m.Gathering.EndsAt &&
            // A gathering they host alone doesn't count: it's released when they join elsewhere
            !(m.Gathering.HostId == userId && m.Gathering.Status == GatheringStatus.Open));

    /// <summary>
    /// After someone joins a gathering, withdraw their other pending requests and
    /// cancel the solo gatherings they host that overlap it.
    /// </summary>
    private async Task ReleaseOverlappingPlansAsync(Guid userId, Gathering joined, DateTime now)
    {
        var otherRequests = await _dbContext.JoinRequests
            .Where(r =>
                r.RequesterId == userId &&
                r.Status == JoinRequestStatus.Pending &&
                r.GatheringId != joined.Id &&
                r.Gathering.StartsAt < joined.EndsAt && joined.StartsAt < r.Gathering.EndsAt)
            .ToListAsync();
        foreach (var request in otherRequests)
        {
            request.Status = JoinRequestStatus.Withdrawn;
            request.RespondedAt = now;
        }

        var soloGatherings = await _dbContext.Gatherings
            .Where(g =>
                g.HostId == userId &&
                g.Id != joined.Id &&
                g.Status == GatheringStatus.Open &&
                g.StartsAt < joined.EndsAt && joined.StartsAt < g.EndsAt)
            .ToListAsync();
        foreach (var gathering in soloGatherings)
        {
            gathering.Status = GatheringStatus.Cancelled;
            gathering.EndedAt = now;
            gathering.UpdatedAt = now;

            var requestsToIt = await _dbContext.JoinRequests
                .Where(r => r.GatheringId == gathering.Id && r.Status == JoinRequestStatus.Pending)
                .ToListAsync();
            foreach (var request in requestsToIt)
            {
                request.Status = JoinRequestStatus.Withdrawn;
                request.RespondedAt = now;
            }
        }
    }

    private IQueryable<Gathering> ActiveGatherings(DateTime now) =>
        WithPeople(_dbContext.Gatherings)
            .Where(g => (g.Status == GatheringStatus.Open || g.Status == GatheringStatus.Gathered) && g.EndsAt > now);

    private static IQueryable<Gathering> WithPeople(IQueryable<Gathering> query) =>
        query
            .Include(g => g.Host)
            .Include(g => g.Members)
            .ThenInclude(m => m.User);

    private async Task<HashSet<Guid>> BlockedUserIdsAsync(Guid userId)
    {
        var ids = await _dbContext.Blocks
            .Where(b => b.BlockerId == userId || b.BlockedId == userId)
            .Select(b => b.BlockerId == userId ? b.BlockedId : b.BlockerId)
            .ToListAsync();
        return ids.ToHashSet();
    }

    private async Task<Dictionary<Guid, Guid>> MyPendingRequestIdsAsync(Guid userId)
    {
        var now = DateTime.UtcNow;
        var pending = await _dbContext.JoinRequests
            .Where(r => r.RequesterId == userId && r.Status == JoinRequestStatus.Pending && r.ExpiresAt > now)
            .Select(r => new { r.GatheringId, r.Id })
            .ToListAsync();
        return pending.ToDictionary(r => r.GatheringId, r => r.Id);
    }

    /// <summary>
    /// Tells members, and anyone still waiting to get in, the gathering's new
    /// status and totals, so player and board counts stay current on their screens.
    /// </summary>
    private async Task NotifyGatheringUpdatedAsync(Gathering gathering)
    {
        var now = DateTime.UtcNow;
        var waiting = await _dbContext.JoinRequests
            .Where(r => r.GatheringId == gathering.Id && r.Status == JoinRequestStatus.Pending && r.ExpiresAt > now)
            .Select(r => r.RequesterId)
            .ToListAsync();

        var boards = gathering.BoardCount;
        await _notifier.GatheringUpdatedAsync(
            gathering.Members.Select(m => m.UserId).Concat(waiting).Distinct(),
            new GatheringUpdatedPayload
            {
                GatheringId = gathering.Id,
                Status = FormatStatus(gathering.Status),
                MemberCount = gathering.Members.Count,
                BoardCount = boards,
                ShortOnBoards = Gathering.IsShortOnBoards(gathering.Members.Count, boards)
            });
    }

    private static List<Guid> TurnOffBeacons(IEnumerable<User> users)
    {
        var turnedOff = new List<Guid>();
        foreach (var user in users.Where(u => u.IsAvailable))
        {
            UserService.TurnOffBeacon(user);
            user.UpdatedAt = DateTime.UtcNow;
            turnedOff.Add(user.Id);
        }
        return turnedOff;
    }

    private static Point CreatePoint(double latitude, double longitude)
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        return factory.CreatePoint(new Coordinate(longitude, latitude));
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    private static DateTime ToMicroseconds(DateTime at) => new(at.Ticks - at.Ticks % 10, at.Kind);

    private static DateTime Later(DateTime? current, DateTime candidate) =>
        current.HasValue && current.Value >= candidate ? current.Value : candidate;

    private static string FormatStatus<T>(T status) where T : Enum => status.ToString().ToLowerInvariant();

    private static GatheringDto MapToDto(
        Gathering gathering, Guid viewerId, Point? viewerLocation, IReadOnlyDictionary<Guid, Guid> myPendingRequests)
    {
        var myMember = gathering.Members.FirstOrDefault(m => m.UserId == viewerId);
        var isMember = myMember != null;

        return new GatheringDto
        {
            Id = gathering.Id,
            Host = MapToPerson(
                gathering.Host,
                gathering.Members.FirstOrDefault(m => m.UserId == gathering.HostId)?.BoardCount ?? 0),
            Status = FormatStatus(gathering.Status),
            StartsAt = gathering.StartsAt,
            EndsAt = gathering.EndsAt,
            Note = gathering.Note,
            VenueName = isMember ? gathering.VenueName : null,
            Location = isMember
                ? new LocationDto { Latitude = gathering.Location.Y, Longitude = gathering.Location.X }
                : null,
            ApproximateLocation = new LocationDto
            {
                // Two decimals is roughly a 1 km grid
                Latitude = Math.Round(gathering.Location.Y, 2),
                Longitude = Math.Round(gathering.Location.X, 2)
            },
            DistanceKm = viewerLocation != null ? RoundedDistance(viewerLocation, gathering.Location) : null,
            Members = gathering.Members
                .OrderBy(m => m.JoinedAt)
                .Select(m => MapToPerson(m.User, m.BoardCount))
                .ToList(),
            IsMember = isMember,
            IsHost = gathering.HostId == viewerId,
            MyPendingRequestId = myPendingRequests.TryGetValue(gathering.Id, out var requestId) ? requestId : null,
            KeptOpen = gathering.KeptOpenSince != null,
            AskedIfStillPlaying = gathering.IsActive && myMember != null && !HasAnsweredLatestCheck(gathering, myMember),
            CreatedAt = gathering.CreatedAt
        };
    }

    /// <summary>
    /// Distance rounded up to the next half kilometre, so it can't be used to pin down the venue.
    /// </summary>
    private static decimal RoundedDistance(Point from, Point to)
    {
        var km = GeoDistance.Kilometers(from, to);
        return (decimal)(Math.Ceiling(km * 2) / 2);
    }

    private static JoinRequestDto MapToDto(JoinRequest request) => new()
    {
        Id = request.Id,
        GatheringId = request.GatheringId,
        Requester = MapToPerson(request.Requester, request.BoardCount),
        Message = request.Message,
        Status = FormatStatus(request.Status),
        ExpiresAt = request.ExpiresAt,
        CreatedAt = request.CreatedAt
    };

    private static GatheringMessageDto MapToDto(GatheringMessage message) => new()
    {
        Id = message.Id,
        GatheringId = message.GatheringId,
        Sender = MapToPerson(message.Sender, 0),
        Body = message.Body,
        CreatedAt = message.CreatedAt
    };

    internal static GatheringPersonDto MapToPerson(User user, int boardCount) => new()
    {
        Id = user.Id,
        Username = user.Username,
        FullName = user.FullName,
        PhotoUrl = user.PhotoUrl,
        BoardCount = boardCount,
        FideRating = user.FideRating,
        ChessComRating = user.ChessComRating,
        LichessRating = user.LichessRating
    };
}
