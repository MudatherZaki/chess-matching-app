namespace ChessApp.Backend.DTOs;

public class SendQuickMatchRequest
{
    public Guid RecipientId { get; set; }
    // Boards you'll bring
    public int BoardCount { get; set; }
    // Where you are now, to show them how far away you are
    public double Latitude { get; set; }
    public double Longitude { get; set; }
}

public class AcceptQuickMatchRequest
{
    // Boards you have with you
    public int BoardCount { get; set; }
}

/// <summary>
/// A request to meet and play right now, sent to a player whose beacon is live.
/// </summary>
public class QuickMatchDto
{
    public Guid Id { get; set; }
    public GatheringPersonDto Sender { get; set; } = null!;
    public GatheringPersonDto Recipient { get; set; } = null!;
    // How far the sender is from the recipient's place
    public decimal DistanceKm { get; set; }
    // Kind of public place you'd meet at (Cafe, Park...). The place itself is
    // shown on the gathering once accepted.
    public string? PlaceKind { get; set; }
    public string Status { get; set; } = null!;
    public DateTime ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid? GatheringId { get; set; }
}

public class QuickMatchesResponse
{
    // Pending requests sent to you
    public List<QuickMatchDto> Incoming { get; set; } = new();
    // Your pending request, if any
    public QuickMatchDto? Outgoing { get; set; }
}
