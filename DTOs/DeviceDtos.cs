namespace ChessApp.Backend.DTOs;

public class RegisterDeviceRequest
{
    public string Token { get; set; } = null!;
    // "android" or "ios"
    public string Platform { get; set; } = null!;
    // The app's language, "en" or "ar"; notifications are written in it
    public string? Language { get; set; }
}
