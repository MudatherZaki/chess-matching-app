using NetTopologySuite.Geometries;

namespace ChessApp.Backend.Models;

public enum TournamentSource
{
    Fide,     // Imported once a day from FIDE's list of rated tournaments
    Friendly  // Added by hand by someone allowed to add tournaments
}

/// <summary>
/// A chess tournament people can go to. The app only lists them so players
/// can find events near them; it never records results or scores.
/// </summary>
public class Tournament
{
    public Guid Id { get; set; }
    public TournamentSource Source { get; set; }

    // FIDE's event code, for imported tournaments
    public string? ExternalId { get; set; }

    public string Name { get; set; } = null!;
    public string? City { get; set; }
    // FIDE federation code (EGY, GER, ...) for imported tournaments
    public string? CountryCode { get; set; }
    public string? CountryName { get; set; }
    public string? VenueName { get; set; }
    public string? Address { get; set; }

    // Where it is played. For FIDE tournaments this is the city's centre,
    // since FIDE only gives the city. Null until the city is found.
    public Point? Location { get; set; }

    public DateTime StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }

    // "Standard", "Rapid", "Blitz" or a free description
    public string? TimeControl { get; set; }
    public string? Description { get; set; }
    // Where to find out more or register: FIDE's page, an Instagram post, ...
    public string? Url { get; set; }
    // Phone, WhatsApp or similar, for friendly tournaments
    public string? Contact { get; set; }

    public Guid? CreatedById { get; set; }
    public virtual User? CreatedBy { get; set; }

    // True when Location is the venue itself (an address, a pin someone set),
    // false when it is only the city's centre
    public bool LocationIsPrecise { get; set; }
    // An organizer set the venue by hand; the daily import leaves it alone
    public bool VenueSetManually { get; set; }
    // The organizer's own website (FIDE calendar)
    public string? Website { get; set; }
    // FIDE calendar event this tournament was matched with, if any
    public string? CalendarId { get; set; }

    // FIDE detail page already read (time control, dates)
    public bool DetailsFetched { get; set; }
    // Last time the daily FIDE import still saw it
    public DateTime? LastSeenAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Cached lookup of a city's coordinates, so the daily import asks the
/// geocoder about each city only once. Found = false means it was looked up
/// and not found; it is tried again after a while.
/// </summary>
public class GeocodedPlace
{
    public string Key { get; set; } = null!;
    public bool Found { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public DateTime LookedUpAt { get; set; } = DateTime.UtcNow;
}

/// <summary>When a background import last ran, by name ("fide-calendar").</summary>
public class ImportState
{
    public string Key { get; set; } = null!;
    public DateTime LastRunAt { get; set; }
}
