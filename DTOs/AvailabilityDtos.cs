namespace ChessApp.Backend.DTOs;

public class SetAvailabilityRequest
{
    public bool IsAvailable { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public int ExpiresInHours { get; set; } = 4;
    // Going live: the public place you're at, picked from GET /availability/places.
    // Latitude/Longitude are your GPS position, used to check you're near it.
    public string? PlaceRef { get; set; }
}

public class SetAvailabilityResponse
{
    public bool IsAvailable { get; set; }
    public DateTime ExpiresAt { get; set; }
    public LocationDto Location { get; set; } = null!;
    // Where your beacon is: the public place you picked
    public PublicPlaceDto? Place { get; set; }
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
    // Kind of public place their beacon is at (Cafe, Park...). The place itself
    // is only shown once you're matched.
    public string? PlaceKind { get; set; }
}

public class NearbyUsersResponse
{
    // Where the search was measured from: the position you sent, else your beacon
    public LocationDto Center { get; set; } = null!;
    public List<NearbyUserDto> Users { get; set; } = new();
    public int Count => Users.Count;
}

/// <summary>
/// A named public place (from OpenStreetMap) where a beacon can be dropped
/// </summary>
public class PublicPlaceDto
{
    // OpenStreetMap reference, e.g. "node/123"
    public string Ref { get; set; } = null!;
    public string Name { get; set; } = null!;
    // What kind of place it is: Cafe, Park, Library...
    public string Kind { get; set; } = null!;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public int DistanceMeters { get; set; }
}

public class PublicPlacesResponse
{
    public List<PublicPlaceDto> Places { get; set; } = new();
    public int RadiusMeters { get; set; }
}
