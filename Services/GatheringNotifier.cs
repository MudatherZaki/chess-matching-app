using Microsoft.AspNetCore.SignalR;
using ChessApp.Backend.DTOs;

namespace ChessApp.Backend.Services;

/// <summary>
/// Real-time events for gatherings. Each user's connections join the
/// "user-{id}" group in NotificationHub, so events reach every device they use.
/// </summary>
public interface IGatheringNotifier
{
    Task JoinRequestReceivedAsync(IEnumerable<Guid> memberIds, JoinRequestReceivedPayload payload);

    Task JoinRequestResolvedAsync(Guid requesterId, JoinRequestResolvedPayload payload);

    Task GatheringUpdatedAsync(IEnumerable<Guid> memberIds, GatheringUpdatedPayload payload);

    /// <summary>Tells everyone these players' beacons went off, so they drop out of beacon lists.</summary>
    Task BeaconsOffAsync(IEnumerable<Guid> userIds);

    Task QuickMatchReceivedAsync(Guid recipientId, QuickMatchDto request);

    Task QuickMatchResolvedAsync(IEnumerable<Guid> userIds, QuickMatchResolvedPayload payload);

    Task GatheringMessageReceivedAsync(IEnumerable<Guid> memberIds, GatheringMessageReceivedPayload payload);

    Task GatheringChatReceiptAsync(IEnumerable<Guid> memberIds, GatheringChatReceiptPayload payload);

    Task StillPlayingCheckAsync(IEnumerable<Guid> memberIds, StillPlayingCheckPayload payload);
}

public class HubGatheringNotifier : IGatheringNotifier
{
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly ILogger<HubGatheringNotifier> _logger;

    public HubGatheringNotifier(IHubContext<NotificationHub> hubContext, ILogger<HubGatheringNotifier> logger)
    {
        _hubContext = hubContext;
        _logger = logger;
    }

    public Task JoinRequestReceivedAsync(IEnumerable<Guid> memberIds, JoinRequestReceivedPayload payload) =>
        SendAsync(memberIds, "JoinRequestReceived", payload);

    public Task JoinRequestResolvedAsync(Guid requesterId, JoinRequestResolvedPayload payload) =>
        SendAsync(new[] { requesterId }, "JoinRequestResolved", payload);

    public Task GatheringUpdatedAsync(IEnumerable<Guid> memberIds, GatheringUpdatedPayload payload) =>
        SendAsync(memberIds, "GatheringUpdated", payload);

    public async Task BeaconsOffAsync(IEnumerable<Guid> userIds)
    {
        foreach (var userId in userIds)
        {
            // No location in it: every connected client gets this
            await SendToAllAsync("UserAvailabilityChanged", new UserAvailabilityChangedPayload
            {
                UserId = userId,
                IsAvailable = false
            });
        }
    }

    public Task StillPlayingCheckAsync(IEnumerable<Guid> memberIds, StillPlayingCheckPayload payload) =>
        SendAsync(memberIds, "StillPlayingCheck", payload);

    public Task QuickMatchReceivedAsync(Guid recipientId, QuickMatchDto request) =>
        SendAsync(new[] { recipientId }, "QuickMatchReceived", request);

    public Task QuickMatchResolvedAsync(IEnumerable<Guid> userIds, QuickMatchResolvedPayload payload) =>
        SendAsync(userIds, "QuickMatchResolved", payload);

    private async Task SendToAllAsync(string method, object payload)
    {
        try
        {
            await _hubContext.Clients.All.SendAsync(method, payload);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send {Method} notification", method);
        }
    }

    public Task GatheringMessageReceivedAsync(IEnumerable<Guid> memberIds, GatheringMessageReceivedPayload payload) =>
        SendAsync(memberIds, "GatheringMessageReceived", payload);

    public Task GatheringChatReceiptAsync(IEnumerable<Guid> memberIds, GatheringChatReceiptPayload payload) =>
        SendAsync(memberIds, "GatheringChatReceipt", payload);

    private async Task SendAsync(IEnumerable<Guid> userIds, string method, object payload)
    {
        try
        {
            var groups = userIds.Select(id => $"user-{id}").ToList();
            await _hubContext.Clients.Groups(groups).SendAsync(method, payload);
        }
        catch (Exception ex)
        {
            // Real-time delivery is best effort; the change is already saved
            _logger.LogWarning(ex, "Failed to send {Method} notification", method);
        }
    }
}
