using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using ChessApp.Backend.Data;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Models;

namespace ChessApp.Backend.Services;

/// <summary>
/// Quick matches from the beacon tab: ask a player whose beacon is live to
/// play right now. If they accept, a gathering starts where their beacon is,
/// with the two of you in it.
/// </summary>
public interface IQuickMatchService
{
    Task<QuickMatchDto> SendAsync(Guid senderId, SendQuickMatchRequest request);

    Task<QuickMatchDto> AcceptAsync(Guid requestId, Guid userId, AcceptQuickMatchRequest request);

    Task<QuickMatchDto> DeclineAsync(Guid requestId, Guid userId);

    Task CancelAsync(Guid requestId, Guid userId);

    Task<QuickMatchesResponse> GetMineAsync(Guid userId);

    /// <summary>Expires requests nobody answered in time.</summary>
    Task<int> ExpireStaleAsync();
}

public class QuickMatchService : IQuickMatchService
{
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan GatheringLength = TimeSpan.FromHours(2);

    private static readonly GeometryFactory Geometry = new(new PrecisionModel(), 4326);

    private readonly ApplicationDbContext _dbContext;
    private readonly IGatheringService _gatherings;
    private readonly IGatheringNotifier _notifier;
    private readonly IPushQueue _push;
    private readonly ILogger<QuickMatchService> _logger;

    public QuickMatchService(
        ApplicationDbContext dbContext,
        IGatheringService gatherings,
        IGatheringNotifier notifier,
        IPushQueue push,
        ILogger<QuickMatchService> logger)
    {
        _dbContext = dbContext;
        _gatherings = gatherings;
        _notifier = notifier;
        _push = push;
        _logger = logger;
    }

    public async Task<QuickMatchDto> SendAsync(Guid senderId, SendQuickMatchRequest request)
    {
        var now = DateTime.UtcNow;

        if (request.RecipientId == senderId)
            throw new InvalidOperationException("You can't send a quick match to yourself");

        var sender = await _dbContext.Users.FindAsync(senderId)
            ?? throw new KeyNotFoundException($"User {senderId} not found");

        // A block either way looks the same as a player who isn't there
        var recipient = await _dbContext.Users.FindAsync(request.RecipientId);
        if (recipient == null || !recipient.IsActive || await IsBlockedAsync(senderId, request.RecipientId))
            throw new KeyNotFoundException("That player isn't available");

        if (!BeaconLive(recipient, now))
            throw new InvalidOperationException("Their beacon is off now, so they're not up for a quick match");

        var from = Geometry.CreatePoint(new Coordinate(request.Longitude, request.Latitude));
        var distanceKm = GeoDistance.Kilometers(from, recipient.Location!);
        if (distanceKm > SearchRules.MaxRadiusKm)
            throw new InvalidOperationException("They're too far away for a quick match");

        await ExpireLapsedAsync(now);

        if (await _dbContext.QuickMatchRequests.AnyAsync(r => r.SenderId == senderId && r.Status == QuickMatchStatus.Pending))
            throw new InvalidOperationException("You already have a quick match request out. Cancel it to ask someone else.");

        if (await IsPlayingNowAsync(senderId, now))
            throw new InvalidOperationException("You're already in a gathering right now");
        if (await IsPlayingNowAsync(recipient.Id, now))
            throw new InvalidOperationException("They're already playing with someone");

        var quickMatch = new QuickMatchRequest
        {
            Id = Guid.NewGuid(),
            SenderId = senderId,
            Sender = sender,
            RecipientId = recipient.Id,
            Recipient = recipient,
            SenderBoardCount = request.BoardCount,
            DistanceKm = (decimal)Math.Round(distanceKm, 1),
            Status = QuickMatchStatus.Pending,
            ExpiresAt = now + RequestLifetime,
            CreatedAt = now
        };
        _dbContext.QuickMatchRequests.Add(quickMatch);
        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("Quick match {RequestId} sent from {SenderId} to {RecipientId}",
            quickMatch.Id, senderId, recipient.Id);

        var dto = MapToDto(quickMatch);
        await _notifier.QuickMatchReceivedAsync(recipient.Id, dto);

        _push.Enqueue(new PushNotice(
            new[] { recipient.Id },
            PushKind.QuickMatchRequest,
            new Dictionary<string, string>
            {
                ["name"] = PushTexts.NameOf(sender),
                ["distance"] = PushTexts.Distance(quickMatch.DistanceKm)
            },
            new Dictionary<string, string>
            {
                ["type"] = "quick_match_request",
                ["requestId"] = quickMatch.Id.ToString()
            })
        {
            // No use arriving after it has expired
            TimeToLive = RequestLifetime
        });

        return dto;
    }

    public async Task<QuickMatchDto> AcceptAsync(Guid requestId, Guid userId, AcceptQuickMatchRequest request)
    {
        var now = DateTime.UtcNow;
        var quickMatch = await LoadPendingAsync(requestId, now);

        if (quickMatch.RecipientId != userId)
            throw new UnauthorizedAccessException("Only the player it was sent to can accept it");

        var recipient = quickMatch.Recipient;
        if (!BeaconLive(recipient, now))
            throw new InvalidOperationException("Your beacon is off. Go live again to accept quick matches.");

        // They may have blocked each other since it was sent
        if (await IsBlockedAsync(quickMatch.SenderId, userId))
        {
            quickMatch.Status = QuickMatchStatus.Cancelled;
            quickMatch.RespondedAt = now;
            await _dbContext.SaveChangesAsync();
            throw new KeyNotFoundException($"Quick match {requestId} not found");
        }

        // Meet where the accepter's beacon is. The app reminds both of them
        // to make it somewhere public.
        var gathering = await _gatherings.CreateMatchedAsync(
            host: recipient,
            hostBoards: request.BoardCount,
            guest: quickMatch.Sender,
            guestBoards: quickMatch.SenderBoardCount,
            venueName: $"@{recipient.Username}'s spot",
            location: recipient.Location!,
            duration: GatheringLength);

        quickMatch.Status = QuickMatchStatus.Accepted;
        quickMatch.RespondedAt = now;
        quickMatch.GatheringId = gathering.Id;

        // Both are busy now: drop any other quick match either of them is part of
        var others = await _dbContext.QuickMatchRequests
            .Where(r =>
                r.Id != quickMatch.Id &&
                r.Status == QuickMatchStatus.Pending &&
                (r.SenderId == quickMatch.SenderId || r.RecipientId == quickMatch.SenderId ||
                 r.SenderId == userId || r.RecipientId == userId))
            .ToListAsync();
        foreach (var other in others)
        {
            other.Status = QuickMatchStatus.Cancelled;
            other.RespondedAt = now;
        }

        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("Quick match {RequestId} accepted: gathering {GatheringId}", requestId, gathering.Id);

        await _notifier.QuickMatchResolvedAsync(
            new[] { quickMatch.SenderId, quickMatch.RecipientId },
            Resolved(quickMatch));
        foreach (var other in others)
            await _notifier.QuickMatchResolvedAsync(new[] { other.SenderId, other.RecipientId }, Resolved(other));

        _push.Enqueue(new PushNotice(
            new[] { quickMatch.SenderId },
            PushKind.QuickMatchAccepted,
            new Dictionary<string, string> { ["name"] = PushTexts.NameOf(recipient) },
            new Dictionary<string, string>
            {
                ["type"] = "quick_match_accepted",
                ["requestId"] = quickMatch.Id.ToString(),
                ["gatheringId"] = gathering.Id.ToString()
            }));

        return MapToDto(quickMatch);
    }

    public async Task<QuickMatchDto> DeclineAsync(Guid requestId, Guid userId)
    {
        var now = DateTime.UtcNow;
        var quickMatch = await LoadPendingAsync(requestId, now);

        if (quickMatch.RecipientId != userId)
            throw new UnauthorizedAccessException("Only the player it was sent to can decline it");

        quickMatch.Status = QuickMatchStatus.Declined;
        quickMatch.RespondedAt = now;
        await _dbContext.SaveChangesAsync();

        await _notifier.QuickMatchResolvedAsync(new[] { quickMatch.SenderId }, Resolved(quickMatch));
        return MapToDto(quickMatch);
    }

    public async Task CancelAsync(Guid requestId, Guid userId)
    {
        var now = DateTime.UtcNow;
        var quickMatch = await LoadPendingAsync(requestId, now);

        if (quickMatch.SenderId != userId)
            throw new UnauthorizedAccessException("Only the sender can cancel it");

        quickMatch.Status = QuickMatchStatus.Cancelled;
        quickMatch.RespondedAt = now;
        await _dbContext.SaveChangesAsync();

        await _notifier.QuickMatchResolvedAsync(new[] { quickMatch.RecipientId }, Resolved(quickMatch));
    }

    public async Task<QuickMatchesResponse> GetMineAsync(Guid userId)
    {
        var now = DateTime.UtcNow;
        var pending = await _dbContext.QuickMatchRequests
            .Include(r => r.Sender)
            .Include(r => r.Recipient)
            .Where(r =>
                r.Status == QuickMatchStatus.Pending &&
                r.ExpiresAt > now &&
                (r.SenderId == userId || r.RecipientId == userId))
            .OrderBy(r => r.CreatedAt)
            .ToListAsync();

        return new QuickMatchesResponse
        {
            Incoming = pending.Where(r => r.RecipientId == userId).Select(MapToDto).ToList(),
            Outgoing = pending.Where(r => r.SenderId == userId).Select(MapToDto).FirstOrDefault()
        };
    }

    public async Task<int> ExpireStaleAsync()
    {
        var expired = await ExpireLapsedAsync(DateTime.UtcNow);
        foreach (var request in expired)
            await _notifier.QuickMatchResolvedAsync(new[] { request.SenderId, request.RecipientId }, Resolved(request));
        return expired.Count;
    }

    // =====================================================
    // HELPERS
    // =====================================================

    private async Task<List<QuickMatchRequest>> ExpireLapsedAsync(DateTime now)
    {
        var lapsed = await _dbContext.QuickMatchRequests
            .Where(r => r.Status == QuickMatchStatus.Pending && r.ExpiresAt <= now)
            .ToListAsync();
        foreach (var request in lapsed)
            request.Status = QuickMatchStatus.Expired;
        if (lapsed.Count > 0)
            await _dbContext.SaveChangesAsync();
        return lapsed;
    }

    private async Task<QuickMatchRequest> LoadPendingAsync(Guid requestId, DateTime now)
    {
        var quickMatch = await _dbContext.QuickMatchRequests
            .Include(r => r.Sender)
            .Include(r => r.Recipient)
            .FirstOrDefaultAsync(r => r.Id == requestId)
            ?? throw new KeyNotFoundException($"Quick match {requestId} not found");

        if (quickMatch.Status != QuickMatchStatus.Pending)
            throw new InvalidOperationException("This quick match request is no longer open");

        if (quickMatch.ExpiresAt <= now)
        {
            quickMatch.Status = QuickMatchStatus.Expired;
            await _dbContext.SaveChangesAsync();
            throw new InvalidOperationException("This quick match request has expired");
        }

        return quickMatch;
    }

    private static bool BeaconLive(User user, DateTime now) =>
        user.IsAvailable &&
        user.AvailabilityExpiresAt > now &&
        user.Location != null;

    private Task<bool> IsBlockedAsync(Guid a, Guid b) =>
        _dbContext.Blocks.AnyAsync(x =>
            (x.BlockerId == a && x.BlockedId == b) || (x.BlockerId == b && x.BlockedId == a));

    private Task<bool> IsPlayingNowAsync(Guid userId, DateTime now) =>
        _dbContext.GatheringMembers.AnyAsync(m =>
            m.UserId == userId &&
            m.Gathering.Status == GatheringStatus.Gathered &&
            m.Gathering.StartsAt <= now && m.Gathering.EndsAt > now);

    private static QuickMatchResolvedPayload Resolved(QuickMatchRequest request) => new()
    {
        RequestId = request.Id,
        Status = request.Status.ToString().ToLowerInvariant(),
        GatheringId = request.GatheringId
    };

    private static QuickMatchDto MapToDto(QuickMatchRequest request) => new()
    {
        Id = request.Id,
        Sender = GatheringService.MapToPerson(request.Sender, request.SenderBoardCount),
        Recipient = GatheringService.MapToPerson(request.Recipient, 0),
        DistanceKm = request.DistanceKm,
        Status = request.Status.ToString().ToLowerInvariant(),
        ExpiresAt = request.ExpiresAt,
        CreatedAt = request.CreatedAt,
        GatheringId = request.GatheringId
    };
}
