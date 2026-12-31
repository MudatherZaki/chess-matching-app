using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ChessApp.Backend.Data;
using ChessApp.Backend.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;

namespace ChessApp.Backend.Services;

public class TourneyRadarOptions
{
    public const string Section = "Tournaments:TourneyRadar";

    public bool Enabled { get; set; } = true;
    public string BaseUrl { get; set; } = "https://tourneyradar-api.vercel.app/";
    // Two-letter country codes, as TourneyRadar uses them
    public List<string> Countries { get; set; } = new();
    public int ImportIntervalHours { get; set; } = 24;
}

public record TourneyRadarEvent(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("city")] string? City,
    [property: JsonPropertyName("location")] string? Location,
    [property: JsonPropertyName("country")] string? Country,
    [property: JsonPropertyName("country_code")] string? CountryCode,
    [property: JsonPropertyName("lat")] double? Lat,
    [property: JsonPropertyName("lng")] double? Lng,
    [property: JsonPropertyName("category")] string? Category,
    [property: JsonPropertyName("date")] DateTime? Date,
    [property: JsonPropertyName("end_date")] DateTime? EndDate,
    [property: JsonPropertyName("fide_rated")] bool? FideRated,
    [property: JsonPropertyName("time_control")] string? TimeControl,
    [property: JsonPropertyName("organizer_name")] string? OrganizerName,
    [property: JsonPropertyName("source_url")] string? SourceUrl,
    [property: JsonPropertyName("external_link")] string? ExternalLink,
    [property: JsonPropertyName("registration_link")] string? RegistrationLink);

public record TourneyRadarPage(
    [property: JsonPropertyName("data")] List<TourneyRadarEvent> Data,
    [property: JsonPropertyName("meta")] TourneyRadarMeta? Meta);

public record TourneyRadarMeta([property: JsonPropertyName("hasMore")] bool HasMore);

public interface ITourneyRadarClient
{
    Task<IReadOnlyList<TourneyRadarEvent>> GetUpcomingAsync(string countryCode, CancellationToken ct = default);
}

/// <summary>
/// TourneyRadar (tourneyradar-api.vercel.app) is a free, unofficial API that
/// collects over-the-board tournaments from chess-results.com once a week.
/// </summary>
public class TourneyRadarClient : ITourneyRadarClient
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private readonly HttpClient _http;

    public TourneyRadarClient(HttpClient http) => _http = http;

    public async Task<IReadOnlyList<TourneyRadarEvent>> GetUpcomingAsync(string countryCode, CancellationToken ct = default)
    {
        var all = new List<TourneyRadarEvent>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var result = await _http.GetFromJsonAsync<TourneyRadarPage>(
                $"v1/tournaments?country={Uri.EscapeDataString(countryCode)}&upcoming=true&limit={PageSize}&page={page}", ct);
            if (result?.Data == null)
                break;
            all.AddRange(result.Data);
            if (result.Meta?.HasMore != true)
                break;
        }
        return all;
    }
}

public interface ITourneyRadarImportService
{
    /// <summary>Brings TourneyRadar's tournaments up to date if the interval has passed. Returns how many were added or updated.</summary>
    Task<int> ImportAsync(CancellationToken ct = default);
}

public class TourneyRadarImportService : ITourneyRadarImportService
{
    public const string Prefix = "tr:";
    private const string StateKey = "tourneyradar";
    private static readonly GeometryFactory Geometry = new(new PrecisionModel(), 4326);
    private static readonly TimeSpan KeepEnded = TimeSpan.FromDays(7);
    private static readonly Regex TestName = new(@"^\s*test\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ApplicationDbContext _db;
    private readonly ITourneyRadarClient _client;
    private readonly TourneyRadarOptions _options;
    private readonly ILogger<TourneyRadarImportService> _logger;

    public TourneyRadarImportService(
        ApplicationDbContext db,
        ITourneyRadarClient client,
        IOptions<TourneyRadarOptions> options,
        ILogger<TourneyRadarImportService> logger)
    {
        _db = db;
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Entries without a real city ("Egypt") are pinned to the middle of the
    /// country, and test entries aren't tournaments, so both are skipped.
    /// </summary>
    public static bool IsUsable(TourneyRadarEvent e) =>
        !string.IsNullOrWhiteSpace(e.Name) &&
        !TestName.IsMatch(e.Name) &&
        e.Date != null &&
        e.Lat != null && e.Lng != null &&
        !string.IsNullOrWhiteSpace(e.City) &&
        !string.Equals(e.City.Trim(), e.Country?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether two listings are the same tournament: close dates and similar names.</summary>
    public static bool SameEvent(string nameA, DateTime startA, string nameB, DateTime startB) =>
        Math.Abs((startA.Date - startB.Date).TotalDays) <= 1 &&
        FideImportService.NameSimilarity(nameA, nameB) >= 0.5;

    public async Task<int> ImportAsync(CancellationToken ct = default)
    {
        var state = await _db.ImportStates.FindAsync(new object[] { StateKey }, ct);
        var now = DateTime.UtcNow;
        if (state != null && state.LastRunAt > now.AddHours(-_options.ImportIntervalHours))
            return 0;

        var changed = 0;
        var complete = true;
        var seen = new HashSet<string>();
        foreach (var country in _options.Countries.Select(c => c.Trim().ToUpperInvariant()).Distinct())
        {
            IReadOnlyList<TourneyRadarEvent> events;
            try
            {
                events = await _client.GetUpcomingAsync(country, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException
                or TaskCanceledException && !ct.IsCancellationRequested)
            {
                complete = false;
                _logger.LogWarning(ex, "TourneyRadar import for {Country} failed", country);
                continue;
            }

            var usable = events.Where(IsUsable).GroupBy(e => e.Id).Select(g => g.First()).ToList();
            _logger.LogInformation("TourneyRadar {Country}: {Listed} listed, {Usable} usable", country, events.Count, usable.Count);
            changed += await UpsertAsync(country, usable, now, seen, ct);
        }

        // Upcoming ones no longer listed were withdrawn (only when every country was read)
        if (complete)
        {
            var stale = await _db.Tournaments
                .Where(t => t.ExternalId != null && t.ExternalId.StartsWith(Prefix) && t.StartsAt > now)
                .ToListAsync(ct);
            _db.Tournaments.RemoveRange(stale.Where(t => !seen.Contains(t.ExternalId!)));
        }

        var cutoff = now.Date - KeepEnded;
        var ended = await _db.Tournaments
            .Where(t => t.ExternalId != null && t.ExternalId.StartsWith(Prefix) && (t.EndsAt ?? t.StartsAt) < cutoff)
            .ToListAsync(ct);
        _db.Tournaments.RemoveRange(ended);

        if (complete)
        {
            if (state == null)
                _db.ImportStates.Add(new ImportState { Key = StateKey, LastRunAt = now });
            else
                state.LastRunAt = now;
        }
        await _db.SaveChangesAsync(ct);
        return changed;
    }

    private async Task<int> UpsertAsync(
        string country, List<TourneyRadarEvent> events, DateTime now, HashSet<string> seen, CancellationToken ct)
    {
        var ids = events.Select(e => Prefix + e.Id).ToList();
        var existing = await _db.Tournaments
            .Where(t => t.ExternalId != null && ids.Contains(t.ExternalId))
            .ToDictionaryAsync(t => t.ExternalId!, ct);

        // Tournaments people added themselves (friendly, or FIDE from a pasted link) win over imported copies
        var from = now.Date.AddDays(-1);
        var added = await _db.Tournaments
            .Where(t => t.CreatedById != null && (t.EndsAt ?? t.StartsAt) >= from)
            .Select(t => new { t.Name, t.StartsAt })
            .ToListAsync(ct);

        var changed = 0;
        foreach (var e in events)
        {
            var key = Prefix + e.Id;
            var start = DateTime.SpecifyKind(e.Date!.Value.Date, DateTimeKind.Utc);
            if (added.Any(a => SameEvent(a.Name, a.StartsAt, e.Name!, start)))
            {
                if (existing.TryGetValue(key, out var copy))
                    _db.Tournaments.Remove(copy);
                continue;
            }

            seen.Add(key);
            if (!existing.TryGetValue(key, out var t))
            {
                t = new Tournament { Id = Guid.NewGuid(), ExternalId = key, CreatedAt = now };
                _db.Tournaments.Add(t);
            }

            t.Source = e.FideRated == true ? TournamentSource.Fide : TournamentSource.Friendly;
            t.Name = Truncate(e.Name!.Trim(), 300)!;
            t.City = Truncate(e.City!.Trim(), 200);
            t.CountryCode = country;
            t.CountryName = Truncate(e.Country, 100);
            t.StartsAt = start;
            t.EndsAt = e.EndDate == null ? null : DateTime.SpecifyKind(e.EndDate.Value.Date, DateTimeKind.Utc);
            t.TimeControl = Truncate(CleanTimeControl(e.TimeControl, e.Name!) ?? e.Category, 300);
            t.Url = Truncate(e.SourceUrl, 500);
            t.Website = Truncate(e.ExternalLink ?? e.RegistrationLink, 500);
            t.Contact ??= Truncate(e.OrganizerName, 200);
            if (!t.VenueSetManually)
            {
                if (e.Location != null && !string.Equals(e.Location.Trim(), e.City!.Trim(), StringComparison.OrdinalIgnoreCase))
                    t.Address = Truncate(e.Location.Trim(), 500);
                t.Location = Geometry.CreatePoint(new Coordinate(e.Lng!.Value, e.Lat!.Value));
                t.LocationIsPrecise = false;
            }
            t.LastSeenAt = now;
            t.UpdatedAt = now;
            changed++;
        }
        return changed;
    }

    // Some entries have the tournament name in place of the time control
    private static string? CleanTimeControl(string? tc, string name)
    {
        if (string.IsNullOrWhiteSpace(tc) || tc.Trim().StartsWith(name.Trim(), StringComparison.OrdinalIgnoreCase))
            return null;
        // "Time control (Standard) 90+30" -> "Standard: 90+30"
        var clean = Regex.Replace(tc, @"^Time control\s*", "", RegexOptions.IgnoreCase).Trim();
        return Regex.Replace(clean, @"^\((\w+)\)\s*", "$1: ");
    }

    private static string? Truncate(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Length <= max ? s : s[..max];
}

public class TourneyRadarImportWorker : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TourneyRadarOptions _options;
    private readonly ILogger<TourneyRadarImportWorker> _logger;

    public TourneyRadarImportWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<TourneyRadarOptions> options,
        ILogger<TourneyRadarImportWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled || _options.Countries.Count == 0)
            return;

        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var changed = await scope.ServiceProvider.GetRequiredService<ITourneyRadarImportService>()
                    .ImportAsync(stoppingToken);
                if (changed > 0)
                    _logger.LogInformation("TourneyRadar import: {Count} tournaments added or updated", changed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "TourneyRadar import failed");
            }

            try { await Task.Delay(TickInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
