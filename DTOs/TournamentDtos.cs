namespace ChessApp.Backend.DTOs;

public class TournamentDto
{
    public Guid Id { get; set; }
    // "fide" or "friendly"
    public string Source { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string? City { get; set; }
    public string? CountryName { get; set; }
    public string? VenueName { get; set; }
    public string? Address { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    // True when the position is only the city's centre (FIDE gives no venue)
    public bool LocationIsApproximate { get; set; }
    public decimal? DistanceKm { get; set; }
    public DateTime StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }
    public string? TimeControl { get; set; }
    public string? Description { get; set; }
    public string? Url { get; set; }
    public string? Contact { get; set; }
    // The organizer's own website (from FIDE's calendar)
    public string? Website { get; set; }
    public string? CreatedByUsername { get; set; }
    // Whether the viewer may edit or delete it
    public bool CanEdit { get; set; }
    // Whether the viewer may set the exact venue of this FIDE tournament
    public bool CanSetVenue { get; set; }
}

public class SetTournamentVenueRequest
{
    public string? VenueName { get; set; }
    public string? Address { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
}

public class TournamentsResponse
{
    public List<TournamentDto> Tournaments { get; set; } = new();
}

public class TournamentPermissionsResponse
{
    public bool IsAdmin { get; set; }
    public bool CanAddTournaments { get; set; }
}

public class SaveTournamentRequest
{
    public string Name { get; set; } = null!;
    public string? VenueName { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public DateTime StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }
    public string? TimeControl { get; set; }
    public string? Description { get; set; }
    public string? Url { get; set; }
    public string? Contact { get; set; }
    // A FIDE-rated tournament added by hand from its FIDE page: the event code
    // from ratings.fide.com (tournament_information.phtml?event=CODE). Only read when adding.
    public string? FideEventId { get; set; }
}

public class OrganizerDto
{
    public Guid Id { get; set; }
    public string Username { get; set; } = null!;
    public string? FullName { get; set; }
    public string Email { get; set; } = null!;
    public string? PhotoUrl { get; set; }
    public bool IsAdmin { get; set; }
    public bool CanAddTournaments { get; set; }
}

public class OrganizersResponse
{
    public List<OrganizerDto> Users { get; set; } = new();
}

public class SetTournamentPermissionRequest
{
    public bool CanAddTournaments { get; set; }
}
