using ChessApp.Backend.Data;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Models;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;

namespace ChessApp.Backend.Services;

public interface ITournamentService
{
    Task<TournamentsResponse> GetNearbyAsync(
        Guid userId, double latitude, double longitude, int radiusKm, string? source, int limit = 100);
    Task<TournamentDto> GetAsync(Guid userId, Guid tournamentId);
    Task<TournamentPermissionsResponse> GetPermissionsAsync(Guid userId);
    Task<TournamentDto> CreateAsync(Guid userId, SaveTournamentRequest request);
    Task<TournamentDto> UpdateAsync(Guid userId, Guid tournamentId, SaveTournamentRequest request);
    Task DeleteAsync(Guid userId, Guid tournamentId);
    Task<TournamentDto> SetVenueAsync(Guid userId, Guid tournamentId, SetTournamentVenueRequest request);

    // Admin only
    Task<OrganizersResponse> SearchUsersAsync(Guid adminId, string? search);
    Task<OrganizerDto> SetPermissionAsync(Guid adminId, Guid userId, bool canAddTournaments);
}

public class TournamentService : ITournamentService
{
    private static readonly GeometryFactory Geometry = new(new PrecisionModel(), 4326);

    private readonly ApplicationDbContext _db;
    private readonly IAdminAccess _admins;
    private readonly ILogger<TournamentService> _logger;

    public TournamentService(ApplicationDbContext db, IAdminAccess admins, ILogger<TournamentService> logger)
    {
        _db = db;
        _admins = admins;
        _logger = logger;
    }

    public async Task<TournamentsResponse> GetNearbyAsync(
        Guid userId, double latitude, double longitude, int radiusKm, string? source, int limit = 100)
    {
        var origin = Geometry.CreatePoint(new Coordinate(longitude, latitude));
        var radiusMeters = radiusKm * 1000.0;
        var today = DateTime.UtcNow.Date;
        var viewer = await ViewerAsync(userId);

        var query = _db.Tournaments
            .Include(t => t.CreatedBy)
            .Where(t => t.Location != null && (t.EndsAt ?? t.StartsAt) >= today)
            .Where(t => t.Location!.Distance(origin) <= radiusMeters);

        if (string.Equals(source, "fide", StringComparison.OrdinalIgnoreCase))
            query = query.Where(t => t.Source == TournamentSource.Fide);
        else if (string.Equals(source, "friendly", StringComparison.OrdinalIgnoreCase))
            query = query.Where(t => t.Source == TournamentSource.Friendly);

        var tournaments = await query
            .OrderBy(t => t.StartsAt)
            .Take(limit * 2)
            .ToListAsync();

        var response = new TournamentsResponse();
        // The database measures on the globe; check again here in kilometres
        // so a provider without geography support gives the same answer
        foreach (var t in tournaments)
        {
            if (GeoDistance.Kilometers(origin, t.Location!) > radiusKm)
                continue;
            response.Tournaments.Add(MapToDto(t, viewer, origin));
            if (response.Tournaments.Count >= limit)
                break;
        }
        return response;
    }

    public async Task<TournamentDto> GetAsync(Guid userId, Guid tournamentId)
    {
        var tournament = await _db.Tournaments
            .Include(t => t.CreatedBy)
            .FirstOrDefaultAsync(t => t.Id == tournamentId)
            ?? throw new KeyNotFoundException("Tournament not found");
        return MapToDto(tournament, await ViewerAsync(userId), null);
    }

    public async Task<TournamentPermissionsResponse> GetPermissionsAsync(Guid userId)
    {
        var viewer = await ViewerAsync(userId);
        return new TournamentPermissionsResponse
        {
            IsAdmin = viewer.IsAdmin,
            CanAddTournaments = viewer.CanAdd,
        };
    }

    public async Task<TournamentDto> CreateAsync(Guid userId, SaveTournamentRequest request)
    {
        var viewer = await ViewerAsync(userId);
        if (!viewer.CanAdd)
            throw new UnauthorizedAccessException("You don't have permission to add tournaments");

        var now = DateTime.UtcNow;
        var fideCode = string.IsNullOrWhiteSpace(request.FideEventId) ? null : request.FideEventId.Trim();
        if (fideCode != null &&
            await _db.Tournaments.AnyAsync(t => t.Source == TournamentSource.Fide && t.ExternalId == fideCode))
            throw new InvalidOperationException("This FIDE tournament is already listed");

        var tournament = new Tournament
        {
            Id = Guid.NewGuid(),
            Source = fideCode == null ? TournamentSource.Friendly : TournamentSource.Fide,
            ExternalId = fideCode,
            CreatedById = userId,
            CreatedAt = now,
        };
        Apply(tournament, request, now);
        if (fideCode != null)
        {
            tournament.Url ??= FideImportService.EventUrl(fideCode);
            // The person placed the pin, so the daily import (if it runs again) keeps it
            tournament.VenueSetManually = true;
        }

        _db.Tournaments.Add(tournament);

        // An imported copy of the same tournament gives way to the one added by hand
        var from = tournament.StartsAt.Date.AddDays(-1);
        var to = tournament.StartsAt.Date.AddDays(2);
        var copies = await _db.Tournaments
            .Where(t => t.ExternalId != null && t.ExternalId.StartsWith(TourneyRadarImportService.Prefix) &&
                        t.StartsAt >= from && t.StartsAt < to)
            .ToListAsync();
        _db.Tournaments.RemoveRange(copies.Where(c =>
            TourneyRadarImportService.SameEvent(c.Name, c.StartsAt, tournament.Name, tournament.StartsAt)));

        await _db.SaveChangesAsync();
        _logger.LogInformation("Tournament {TournamentId} added by {UserId}", tournament.Id, userId);

        tournament.CreatedBy = viewer.User;
        return MapToDto(tournament, viewer, null);
    }

    public async Task<TournamentDto> UpdateAsync(Guid userId, Guid tournamentId, SaveTournamentRequest request)
    {
        var viewer = await ViewerAsync(userId);
        var tournament = await EditableAsync(viewer, tournamentId);

        Apply(tournament, request, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        return MapToDto(tournament, viewer, null);
    }

    public async Task DeleteAsync(Guid userId, Guid tournamentId)
    {
        var viewer = await ViewerAsync(userId);
        var tournament = await EditableAsync(viewer, tournamentId);

        _db.Tournaments.Remove(tournament);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Tournament {TournamentId} deleted by {UserId}", tournamentId, userId);
    }

    // FIDE only gives the city; someone allowed to add tournaments can pin the
    // real venue, and the daily import then leaves it alone
    public async Task<TournamentDto> SetVenueAsync(Guid userId, Guid tournamentId, SetTournamentVenueRequest request)
    {
        var viewer = await ViewerAsync(userId);
        var tournament = await _db.Tournaments
            .Include(t => t.CreatedBy)
            .FirstOrDefaultAsync(t => t.Id == tournamentId)
            ?? throw new KeyNotFoundException("Tournament not found");
        if (!CanSetVenue(tournament, viewer))
            throw new UnauthorizedAccessException("You can't change this tournament's venue");

        tournament.VenueName = Clean(request.VenueName);
        tournament.Address = Clean(request.Address);
        tournament.Location = Geometry.CreatePoint(new Coordinate(request.Longitude, request.Latitude));
        tournament.LocationIsPrecise = true;
        tournament.VenueSetManually = true;
        tournament.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        _logger.LogInformation("Venue of tournament {TournamentId} set by {UserId}", tournamentId, userId);
        return MapToDto(tournament, viewer, null);
    }

    public async Task<OrganizersResponse> SearchUsersAsync(Guid adminId, string? search)
    {
        await RequireAdminAsync(adminId);

        var query = _db.Users.Where(u => u.IsActive);
        search = search?.Trim();
        if (string.IsNullOrEmpty(search))
        {
            // Without a search: everyone who can add tournaments now
            query = query.Where(u => u.CanAddTournaments);
        }
        else
        {
            var term = search.ToLowerInvariant();
            query = query.Where(u =>
                u.Email.ToLower().Contains(term) ||
                u.Username.ToLower().Contains(term) ||
                (u.FullName != null && u.FullName.ToLower().Contains(term)));
        }

        var users = await query.OrderBy(u => u.Username).Take(50).ToListAsync();
        return new OrganizersResponse { Users = users.Select(MapToOrganizer).ToList() };
    }

    public async Task<OrganizerDto> SetPermissionAsync(Guid adminId, Guid userId, bool canAddTournaments)
    {
        await RequireAdminAsync(adminId);

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId)
            ?? throw new KeyNotFoundException("User not found");
        user.CanAddTournaments = canAddTournaments;
        user.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        _logger.LogInformation("Admin {AdminId} set CanAddTournaments={Value} for {UserId}",
            adminId, canAddTournaments, userId);
        return MapToOrganizer(user);
    }

    private sealed record Viewer(User User, bool IsAdmin)
    {
        public bool CanAdd => IsAdmin || User.CanAddTournaments;
    }

    private async Task<Viewer> ViewerAsync(Guid userId)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId)
            ?? throw new UnauthorizedAccessException("Invalid user identity");
        return new Viewer(user, _admins.IsAdmin(user.Email));
    }

    private async Task RequireAdminAsync(Guid userId)
    {
        if (!(await ViewerAsync(userId)).IsAdmin)
            throw new UnauthorizedAccessException("Only admins can do this");
    }

    private async Task<Tournament> EditableAsync(Viewer viewer, Guid tournamentId)
    {
        var tournament = await _db.Tournaments
            .Include(t => t.CreatedBy)
            .FirstOrDefaultAsync(t => t.Id == tournamentId)
            ?? throw new KeyNotFoundException("Tournament not found");
        if (!CanEdit(tournament, viewer))
            throw new UnauthorizedAccessException("You can't change this tournament");
        return tournament;
    }

    // Imported FIDE tournaments come from FIDE, so nobody edits them. One added
    // by hand (friendly, or FIDE from its link) can be changed by whoever added
    // it (while they still may add tournaments) or by an admin.
    private static bool CanEdit(Tournament t, Viewer viewer) =>
        (t.Source == TournamentSource.Friendly || t.CreatedById != null) &&
        (viewer.IsAdmin || (t.CreatedById == viewer.User.Id && viewer.User.CanAddTournaments));

    private static bool CanSetVenue(Tournament t, Viewer viewer) =>
        t.Source == TournamentSource.Fide && viewer.CanAdd;

    private static void Apply(Tournament t, SaveTournamentRequest r, DateTime now)
    {
        t.Name = r.Name.Trim();
        t.VenueName = Clean(r.VenueName);
        t.Address = Clean(r.Address);
        t.City = Clean(r.City);
        t.Location = Geometry.CreatePoint(new Coordinate(r.Longitude, r.Latitude));
        t.LocationIsPrecise = true;
        t.StartsAt = r.StartsAt;
        t.EndsAt = r.EndsAt;
        t.TimeControl = Clean(r.TimeControl);
        t.Description = Clean(r.Description);
        t.Url = Clean(r.Url);
        t.Contact = Clean(r.Contact);
        t.UpdatedAt = now;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static TournamentDto MapToDto(Tournament t, Viewer viewer, Point? origin) => new()
    {
        Id = t.Id,
        Source = t.Source.ToString().ToLowerInvariant(),
        Name = t.Name,
        City = t.City,
        CountryName = t.CountryName,
        VenueName = t.VenueName,
        Address = t.Address,
        Latitude = t.Location?.Y,
        Longitude = t.Location?.X,
        LocationIsApproximate = !t.LocationIsPrecise,
        DistanceKm = origin != null && t.Location != null
            ? Math.Round((decimal)GeoDistance.Kilometers(origin, t.Location), 1)
            : null,
        StartsAt = t.StartsAt,
        EndsAt = t.EndsAt,
        TimeControl = t.TimeControl,
        Description = t.Description,
        Url = t.Url,
        Contact = t.Contact,
        Website = t.Website,
        CreatedByUsername = t.CreatedBy?.Username,
        CanEdit = CanEdit(t, viewer),
        CanSetVenue = CanSetVenue(t, viewer),
    };

    private OrganizerDto MapToOrganizer(User u) => new()
    {
        Id = u.Id,
        Username = u.Username,
        FullName = u.FullName,
        Email = u.Email,
        PhotoUrl = u.PhotoUrl,
        IsAdmin = _admins.IsAdmin(u.Email),
        CanAddTournaments = u.CanAddTournaments,
    };
}
