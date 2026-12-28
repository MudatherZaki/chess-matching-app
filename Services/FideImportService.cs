using ChessApp.Backend.Data;
using ChessApp.Backend.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;

namespace ChessApp.Backend.Services;

public interface IFideImportService
{
    /// <summary>
    /// Brings FIDE tournaments up to date, one federation at a time. Federations
    /// checked within the import interval are skipped, so an import that was
    /// cut short (the server went to sleep) carries on where it stopped.
    /// Returns how many tournaments were added or updated.
    /// </summary>
    Task<int> ImportAsync(CancellationToken ct = default);
}

public class FideImportService : IFideImportService
{
    private static readonly GeometryFactory Geometry = new(new PrecisionModel(), 4326);

    // Ended tournaments stay this long, then they are removed
    private static readonly TimeSpan KeepEnded = TimeSpan.FromDays(7);

    private readonly ApplicationDbContext _db;
    private readonly IFideClient _fide;
    private readonly IGeocoder _geocoder;
    private readonly FideOptions _options;
    private readonly ILogger<FideImportService> _logger;

    public FideImportService(
        ApplicationDbContext db,
        IFideClient fide,
        IGeocoder geocoder,
        IOptions<FideOptions> options,
        ILogger<FideImportService> logger)
    {
        _db = db;
        _fide = fide;
        _geocoder = geocoder;
        _options = options.Value;
        _logger = logger;
    }

    public static string EventUrl(string code) =>
        $"https://ratings.fide.com/tournament_information.phtml?event={Uri.EscapeDataString(code)}";

    public async Task<int> ImportAsync(CancellationToken ct = default)
    {
        var countries = await _fide.GetCountriesAsync(ct);
        if (_options.Countries.Count > 0)
        {
            var wanted = new HashSet<string>(_options.Countries.Select(c => c.Trim().ToUpperInvariant()));
            countries = countries.Where(c => wanted.Contains(c.Code)).ToList();
        }

        var now = DateTime.UtcNow;
        var freshSince = now.AddHours(-_options.ImportIntervalHours);

        // Federations whose tournaments were refreshed recently don't need it again
        var lastSeen = await _db.Tournaments
            .Where(t => t.Source == TournamentSource.Fide && t.CountryCode != null && t.LastSeenAt != null)
            .GroupBy(t => t.CountryCode!)
            .Select(g => new { Country = g.Key, LastSeen = g.Max(t => t.LastSeenAt) })
            .ToDictionaryAsync(x => x.Country, x => x.LastSeen, ct);

        var changed = 0;
        foreach (var country in countries.OrderBy(c => lastSeen.GetValueOrDefault(c.Code) ?? DateTime.MinValue))
        {
            if (lastSeen.GetValueOrDefault(country.Code) > freshSince)
                continue;

            try
            {
                changed += await ImportCountryAsync(country, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
            {
                _logger.LogWarning(ex, "FIDE import for {Country} failed", country.Code);
            }
        }

        await RemoveEndedAsync(now, ct);
        return changed;
    }

    private async Task<int> ImportCountryAsync(FideCountry country, CancellationToken ct)
    {
        await Pause(ct);
        var rows = await _fide.GetTournamentsAsync(country.Code, ct);

        var now = DateTime.UtcNow;
        var today = now.Date;

        // Only tournaments that haven't finished yet
        var upcoming = rows
            .Where(r => r.StartsAt != null && (r.EndsAt ?? r.StartsAt) >= today)
            .GroupBy(r => r.Code)
            .Select(g => g.First())
            .ToList();

        var codes = upcoming.Select(r => r.Code).ToList();
        var existing = await _db.Tournaments
            .Where(t => t.Source == TournamentSource.Fide && t.ExternalId != null && codes.Contains(t.ExternalId))
            .ToDictionaryAsync(t => t.ExternalId!, ct);

        foreach (var row in upcoming)
        {
            if (!existing.TryGetValue(row.Code, out var tournament))
            {
                tournament = new Tournament
                {
                    Id = Guid.NewGuid(),
                    Source = TournamentSource.Fide,
                    ExternalId = row.Code,
                    CreatedAt = now,
                };
                _db.Tournaments.Add(tournament);
            }

            tournament.Name = Truncate(row.Name, 300)!;
            tournament.City = Truncate(row.City, 200) ?? tournament.City;
            tournament.CountryCode = country.Code;
            tournament.CountryName = Truncate(country.Name, 100);
            tournament.StartsAt = row.StartsAt!.Value;
            tournament.EndsAt = row.EndsAt ?? tournament.EndsAt;
            tournament.Url = EventUrl(row.Code);
            tournament.LastSeenAt = now;
            tournament.UpdatedAt = now;

            if (!tournament.DetailsFetched)
            {
                await Pause(ct);
                try
                {
                    var details = await _fide.GetDetailsAsync(row.Code, ct);
                    if (details != null)
                    {
                        tournament.TimeControl = Truncate(details.TimeControl, 300);
                        tournament.City ??= Truncate(details.City, 200);
                        tournament.EndsAt ??= details.EndsAt;
                    }
                    tournament.DetailsFetched = true;
                }
                catch (HttpRequestException ex)
                {
                    _logger.LogInformation(ex, "FIDE details for {Code} not read; trying next import", row.Code);
                }
            }

            if (tournament.Location == null && tournament.City != null)
            {
                var place = await _geocoder.FindCityAsync(tournament.City, country.Name, ct);
                if (place != null)
                    tournament.Location = Geometry.CreatePoint(new Coordinate(place.Value.Longitude, place.Value.Latitude));
            }
        }

        // Upcoming tournaments that FIDE no longer lists were withdrawn
        var seen = codes.ToHashSet();
        var withdrawn = await _db.Tournaments
            .Where(t => t.Source == TournamentSource.Fide && t.CountryCode == country.Code &&
                        t.ExternalId != null && t.StartsAt > now)
            .ToListAsync(ct);
        _db.Tournaments.RemoveRange(withdrawn.Where(t => !seen.Contains(t.ExternalId!)));

        await _db.SaveChangesAsync(ct);
        return upcoming.Count;
    }

    private async Task RemoveEndedAsync(DateTime now, CancellationToken ct)
    {
        var cutoff = now.Date - KeepEnded;
        var ended = await _db.Tournaments
            .Where(t => t.Source == TournamentSource.Fide && (t.EndsAt ?? t.StartsAt) < cutoff)
            .ToListAsync(ct);
        if (ended.Count == 0)
            return;

        _db.Tournaments.RemoveRange(ended);
        await _db.SaveChangesAsync(ct);
    }

    private Task Pause(CancellationToken ct) =>
        _options.RequestDelayMs > 0 ? Task.Delay(_options.RequestDelayMs, ct) : Task.CompletedTask;

    private static string? Truncate(string? s, int max) =>
        s == null ? null : s.Length <= max ? s : s[..max];
}

/// <summary>Runs the FIDE import about once a day.</summary>
public class TournamentImportWorker : BackgroundService
{
    // Checks hourly; each federation is only refreshed once per import interval
    private static readonly TimeSpan TickInterval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly FideOptions _options;
    private readonly ILogger<TournamentImportWorker> _logger;

    public TournamentImportWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<FideOptions> options,
        ILogger<TournamentImportWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
            return;

        // Let the server finish starting up first
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
        catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(TickInterval);
        do
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var changed = await scope.ServiceProvider.GetRequiredService<IFideImportService>()
                    .ImportAsync(stoppingToken);
                if (changed > 0)
                    _logger.LogInformation("FIDE import refreshed {Count} tournaments", changed);
            }
            catch (OperationCanceledException)
            {
                // Shutting down
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "FIDE tournament import failed");
            }
        }
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken));
    }
}
