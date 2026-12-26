namespace ChessApp.Backend.Models;

/// <summary>
/// A phone that can receive push notifications for a user: its Firebase Cloud
/// Messaging token, and the language the app was using so notices arrive in it.
/// </summary>
public class DeviceToken
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }
    public virtual User User { get; set; } = null!;

    public string Token { get; set; } = null!;

    // "android" or "ios"
    public string Platform { get; set; } = null!;

    // "en" or "ar"
    public string Language { get; set; } = "en";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;
}
