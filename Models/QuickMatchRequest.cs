namespace ChessApp.Backend.Models;

/// <summary>
/// A request from one player to another player whose beacon is live, to meet
/// and play right now. Accepting it creates a gathering at the recipient's
/// beacon place, with both of them as members.
/// </summary>
public class QuickMatchRequest
{
    public Guid Id { get; set; }

    public Guid SenderId { get; set; }
    public virtual User Sender { get; set; } = null!;

    public Guid RecipientId { get; set; }
    public virtual User Recipient { get; set; } = null!;

    // Boards the sender will bring
    public int SenderBoardCount { get; set; }

    // Distance from the sender to the recipient's beacon when it was sent, in km
    public decimal DistanceKm { get; set; }

    public QuickMatchStatus Status { get; set; } = QuickMatchStatus.Pending;
    public DateTime ExpiresAt { get; set; }
    public DateTime? RespondedAt { get; set; }

    // The gathering created when it was accepted
    public Guid? GatheringId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
