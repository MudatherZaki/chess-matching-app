namespace ChessApp.Backend.DTOs;

public class SetAvailabilityRequest
{
    public bool IsAvailable { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public int ExpiresInHours { get; set; } = 4;

    // How long the beacon stays on, in minutes. When set it wins over
    // ExpiresInHours, so players can pick any length (e.g. 90 min, or
    // "until 5 PM"). Older app builds send only ExpiresInHours.
    public int? ExpiresInMinutes { get; set; }

    public TimeSpan BeaconLength =>
        ExpiresInMinutes is int minutes ? TimeSpan.FromMinutes(minutes) : TimeSpan.FromHours(ExpiresInHours);
}

public class SetAvailabilityResponse
{
    public bool IsAvailable { get; set; }
    public DateTime ExpiresAt { get; set; }
    public LocationDto Location { get; set; } = null!;
}

public class LocationDto
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public string? Address { get; set; }
}

public class NearbyUserDto
{
    public Guid Id { get; set; }
    public string Username { get; set; } = null!;
    public string? FullName { get; set; }
    public string? PhotoUrl { get; set; }
    public string? Bio { get; set; }

    public int? FideRating { get; set; }
    public int? ChessComRating { get; set; }
    public int? LichessRating { get; set; }

    public decimal DistanceKm { get; set; }
    public DateTime? AvailableUntil { get; set; }
}

public class NearbyUsersResponse
{
    // Where the search was measured from: the position you sent, else your beacon
    public LocationDto Center { get; set; } = null!;
    public List<NearbyUserDto> Users { get; set; } = new();
    public int Count => Users.Count;
}

