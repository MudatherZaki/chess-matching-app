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

    /// <summary>True when part of the last import couldn't reach FIDE, so it should be tried again soon.</summary>
    bool LastRunFailed { get; }
}

public class FideImportService : IFideImportService
{
    private static readonly GeometryFactory Geometry = new(new PrecisionModel(), 4326);

    // Ended tournaments stay this long, then they are removed
    private static readonly TimeSpan KeepEnded = TimeSpan.FromDays(7);

    private readonly ApplicationDbContext _db;
    private readonly IFideClient _fide;
    private readonly IFideCalendarClient _calendar;
    private readonly IGeocoder _geocoder;
    private readonly FideOptions _options;
    private readonly ILogger<FideImportService> _logger;

    public FideImportService(
        ApplicationDbContext db,
        IFideClient fide,
        IFideCalendarClient calendar,
        IGeocoder geocoder,
        IOptions<FideOptions> options,
        ILogger<FideImportService> logger)
    {
        _db = db;
        _fide = fide;
        _calendar = calendar;
        _geocoder = geocoder;
        _options = options.Value;
        _logger = logger;
    }

    public bool LastRunFailed { get; private set; }

    public static string EventUrl(string code) =>
        $"https://ratings.fide.com/tournament_information.phtml?event={Uri.EscapeDataString(code)}";

    public async Task<int> ImportAsync(CancellationToken ct = default)
    {
        var countries = await GetCountriesAsync(ct);
        _logger.LogInformation("FIDE import: checking {Count} federations", countries.Count);

        var now = DateTime.UtcNow;
        var freshSince = now.AddHours(-_options.ImportIntervalHours);

        // Federations whose tournaments were refreshed recently don't need it again
        var lastSeen = await _db.Tournaments
            .Where(t => t.Source == TournamentSource.Fide && t.CountryCode != null && t.LastSeenAt != null)
            .GroupBy(t => t.CountryCode!)
            .Select(g => new { Country = g.Key, LastSeen = g.Max(t => t.LastSeenAt) })
            .ToDictionaryAsync(x => x.Country, x => x.LastSeen, ct);

        var changed = 0;
        var failed = false;
        foreach (var country in countries.OrderBy(c => lastSeen.GetValueOrDefault(c.Code) ?? DateTime.MinValue))
        {
            if (lastSeen.GetValueOrDefault(country.Code) > freshSince)
                continue;

            try
            {
                changed += await ImportCountryAsync(country, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException
                or TaskCanceledException && !ct.IsCancellationRequested)
            {
                failed = true;
                _logger.LogWarning(ex, "FIDE import for {Country} failed", country.Code);
            }
        }

        try
        {
            changed += await ImportCalendarAsync(countries, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            failed = true;
            _logger.LogWarning(ex, "FIDE calendar import failed");
        }

        await RemoveEndedAsync(now, ct);
        LastRunFailed = failed;
        return changed;
    }

    // Names for federations when FIDE's country list can't be read
    private static readonly Dictionary<string, string> KnownCountries = new()
    {
        ["EGY"] = "Egypt",
        ["SAU"] = "Saudi Arabia",
        ["UAE"] = "United Arab Emirates",
        ["JOR"] = "Jordan",
        ["LBA"] = "Libya",
        ["SUD"] = "Sudan",
        ["TUN"] = "Tunisia",
        ["ALG"] = "Algeria",
        ["MAR"] = "Morocco",
        ["QAT"] = "Qatar",
        ["KUW"] = "Kuwait",
        ["BRN"] = "Bahrain",
        ["OMA"] = "Oman",
        ["LBN"] = "Lebanon",
        ["IRQ"] = "Iraq",
        ["SYR"] = "Syria",
        ["PLE"] = "Palestine",
        ["YEM"] = "Yemen",
    };

    private async Task<IReadOnlyList<FideCountry>> GetCountriesAsync(CancellationToken ct)
    {
        var all = _options.Countries.Count == 0 ||
            _options.Countries.Any(c => string.Equals(c.Trim(), "ALL", StringComparison.OrdinalIgnoreCase));
        if (all)
            return await _fide.GetCountriesAsync(ct);

        // A fixed list doesn't need FIDE's country page, except for names it doesn't know
        var wanted = _options.Countries.Select(c => c.Trim().ToUpperInvariant()).Distinct().ToList();
        IReadOnlyList<FideCountry> listed = Array.Empty<FideCountry>();
        if (wanted.Any(c => !KnownCountries.ContainsKey(c)))
        {
            try
            {
                listed = await _fide.GetCountriesAsync(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "FIDE country list could not be read; using codes only");
            }
        }

        return wanted
            .Select(code => listed.FirstOrDefault(c => c.Code == code)
                ?? new FideCountry(code, KnownCountries.GetValueOrDefault(code, code)))
            .ToList();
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
        _logger.LogInformation("FIDE import {Country}: {Rows} listed, {Upcoming} not finished",
            country.Code, rows.Count, upcoming.Count);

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

            if (tournament.Location == null && !tournament.VenueSetManually && tournament.City != null)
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
                        t.ExternalId != null && !t.ExternalId.StartsWith(CalendarPrefix) &&
                        !t.ExternalId.StartsWith(TourneyRadarImportService.Prefix) && t.StartsAt > now)
            .ToListAsync(ct);
        _db.Tournaments.RemoveRange(withdrawn.Where(t => !seen.Contains(t.ExternalId!)));

        await _db.SaveChangesAsync(ct);
        return upcoming.Count;
    }

    public const string CalendarPrefix = "cal:";
    private const string CalendarStateKey = "fide-calendar";
    // How far ahead to read FIDE's calendar
    private static readonly TimeSpan CalendarHorizon = TimeSpan.FromDays(365);
    private const int MaxCalendarPages = 60;

    /// <summary>
    /// Reads FIDE's events calendar, where organizers list their events with
    /// the venue's address, a website and notes. An event that is also in the
    /// rated list fills in that tournament's venue and details; one that isn't
    /// is added on its own. Runs once per import interval.
    /// </summary>
    private async Task<int> ImportCalendarAsync(IReadOnlyList<FideCountry> countries, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var state = await _db.ImportStates.FindAsync(new object[] { CalendarStateKey }, ct);
        if (state != null && state.LastRunAt > now.AddHours(-_options.ImportIntervalHours))
            return 0;

        var names = countries.ToDictionary(c => c.Code, c => c.Name);
        var known = (await _db.Tournaments
                .Where(t => t.CalendarId != null)
                .Select(t => t.CalendarId!)
                .ToListAsync(ct))
            .ToHashSet();

        var listings = new List<FideCalendarListing>();
        for (var page = 1; page <= MaxCalendarPages; page++)
        {
            await Pause(ct);
            var rows = await _calendar.GetPageAsync(now.Date, now.Date + CalendarHorizon, page, ct);
            var fresh = rows.Where(r => listings.All(l => l.Id != r.Id)).ToList();
            if (fresh.Count == 0)
                break;
            listings.AddRange(fresh);
        }

        var changed = 0;
        foreach (var listing in listings)
        {
            // Only the federations being imported; already-read events are left alone
            if (listing.CountryCode == null || !names.ContainsKey(listing.CountryCode) || known.Contains(listing.Id))
                continue;

            await Pause(ct);
            var ev = await _calendar.GetEventAsync(listing.Id, ct);
            if (ev == null || ev.IsOnline || ev.StartsAt == null || (ev.EndsAt ?? ev.StartsAt) < now.Date)
                continue;

            var tournament = await MatchRatedAsync(listing.CountryCode, ev, ct);
            if (tournament == null)
            {
                tournament = new Tournament
                {
                    Id = Guid.NewGuid(),
                    Source = TournamentSource.Fide,
                    ExternalId = CalendarPrefix + ev.Id,
                    Name = Truncate(ev.Name, 300)!,
                    City = Truncate(ev.City, 200),
                    CountryCode = listing.CountryCode,
                    CountryName = Truncate(names[listing.CountryCode], 100),
                    StartsAt = ev.StartsAt.Value,
                    EndsAt = ev.EndsAt,
                    Url = FideCalendarClient.EventUrl(ev.Id),
                    DetailsFetched = true,
                    CreatedAt = now,
                };
                _db.Tournaments.Add(tournament);
            }

            tournament.CalendarId = ev.Id;
            tournament.LastSeenAt = now;
            tournament.UpdatedAt = now;
            tournament.Website = Truncate(ev.Website, 500) ?? tournament.Website;
            tournament.Contact ??= Truncate(ev.Email, 200);
            tournament.Description ??= Truncate(ev.Description, 4000);
            tournament.TimeControl ??= Truncate(ev.TimeControl, 300);

            if (!tournament.VenueSetManually)
            {
                // The address field, or else a place written in the notes
                var venue = Truncate(ev.Venue, 200);
                var address = Truncate(ev.Address, 500) ?? Truncate(VenueText.FromNotes(ev.Description), 500);
                tournament.VenueName = venue ?? tournament.VenueName;
                tournament.Address = address ?? tournament.Address;

                var place = address ?? venue;
                if (place != null)
                {
                    var found = await _geocoder.FindPlaceAsync(place, ev.City ?? tournament.City, names[listing.CountryCode], ct);
                    if (found != null)
                    {
                        tournament.Location = Geometry.CreatePoint(new Coordinate(found.Value.Longitude, found.Value.Latitude));
                        tournament.LocationIsPrecise = true;
                    }
                }
                if (tournament.Location == null && tournament.City != null)
                {
                    var city = await _geocoder.FindCityAsync(tournament.City, names[listing.CountryCode], ct);
                    if (city != null)
                        tournament.Location = Geometry.CreatePoint(new Coordinate(city.Value.Longitude, city.Value.Latitude));
                }
            }

            await _db.SaveChangesAsync(ct);
            changed++;
        }

        state ??= _db.ImportStates.Add(new ImportState { Key = CalendarStateKey }).Entity;
        state.LastRunAt = now;
        await _db.SaveChangesAsync(ct);
        return changed;
    }

    // The same tournament in the rated list: same federation, starting within
    // a few days, and a similar name (or the same city on the same day)
    private async Task<Tournament?> MatchRatedAsync(string countryCode, FideCalendarEvent ev, CancellationToken ct)
    {
        var from = ev.StartsAt!.Value.AddDays(-3);
        var to = ev.StartsAt!.Value.AddDays(3);
        var candidates = await _db.Tournaments
            .Where(t => t.Source == TournamentSource.Fide && t.CountryCode == countryCode &&
                        t.CalendarId == null && t.StartsAt >= from && t.StartsAt <= to)
            .ToListAsync(ct);

        return candidates
            .Select(t => (t, score: NameSimilarity(t.Name, ev.Name) +
                                   (SameText(t.City, ev.City) && t.StartsAt.Date == ev.StartsAt.Value.Date ? 0.5 : 0)))
            .Where(x => x.score >= 0.5)
            .OrderByDescending(x => x.score)
            .Select(x => x.t)
            .FirstOrDefault();
    }

    public static double NameSimilarity(string a, string b)
    {
        static HashSet<string> Words(string s) =>
            System.Text.RegularExpressions.Regex.Split(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
                .Where(w => w.Length > 1)
                .ToHashSet();
        var x = Words(a);
        var y = Words(b);
        if (x.Count == 0 || y.Count == 0)
            return 0;
        return (double)x.Intersect(y).Count() / x.Union(y).Count();
    }

    private static bool SameText(string? a, string? b) =>
        a != null && b != null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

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

    // After FIDE didn't answer, try again sooner than the hourly check
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(10);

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

        while (!stoppingToken.IsCancellationRequested)
        {
            var retrySoon = true;
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var importer = scope.ServiceProvider.GetRequiredService<IFideImportService>();
                var changed = await importer.ImportAsync(stoppingToken);
                retrySoon = importer.LastRunFailed;
                _logger.LogInformation("FIDE import done: {Count} tournaments added or updated", changed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Includes request timeouts, which are cancellations that aren't a shutdown
                _logger.LogWarning(ex, "FIDE tournament import failed");
            }

            try { await Task.Delay(retrySoon ? RetryInterval : TickInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
