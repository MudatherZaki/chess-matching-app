using System.Globalization;
using System.Text.Json;
using ChessApp.Backend.Data;
using ChessApp.Backend.Models;
using Microsoft.EntityFrameworkCore;

namespace ChessApp.Backend.Services;

public class GeocodingOptions
{
    public const string Section = "Tournaments:Geocoding";

    // OpenStreetMap's Nominatim: free, at most one request a second, results
    // must be cached and the app must say who it is in its User-Agent
    public string BaseUrl { get; set; } = "https://nominatim.openstreetmap.org/";
    public string UserAgent { get; set; } = "BlitzMate/0.1 (chess tournament listing)";
    public int RequestDelayMs { get; set; } = 1100;
    // A city that wasn't found is asked about again after this many days
    public int RetryNotFoundDays { get; set; } = 30;
}

public interface IGeocoder
{
    /// <summary>Coordinates of a city, or null if it can't be found.</summary>
    Task<(double Latitude, double Longitude)?> FindCityAsync(string city, string? countryName, CancellationToken ct = default);

    /// <summary>Coordinates of a venue or street address in a city, or null if it can't be found.</summary>
    Task<(double Latitude, double Longitude)?> FindPlaceAsync(string place, string? city, string? countryName, CancellationToken ct = default);
}

/// <summary>
/// Looks up a city's coordinates with Nominatim, remembering every answer in
/// the database so each city is asked about once.
/// </summary>
public class NominatimGeocoder : IGeocoder
{
    private readonly HttpClient _http;
    private readonly ApplicationDbContext _db;
    private readonly GeocodingOptions _options;
    private readonly ILogger<NominatimGeocoder> _logger;

    public NominatimGeocoder(
        HttpClient http,
        ApplicationDbContext db,
        Microsoft.Extensions.Options.IOptions<GeocodingOptions> options,
        ILogger<NominatimGeocoder> logger)
    {
        _http = http;
        _db = db;
        _options = options.Value;
        _logger = logger;
    }

    public static string CacheKey(string city, string? countryName) =>
        $"{city.Trim().ToLowerInvariant()}|{countryName?.Trim().ToLowerInvariant()}";

    public Task<(double Latitude, double Longitude)?> FindCityAsync(
        string city, string? countryName, CancellationToken ct = default) =>
        FindAsync(CityNames.ForGeocoding(city), countryName, ct);

    public Task<(double Latitude, double Longitude)?> FindPlaceAsync(
        string place, string? city, string? countryName, CancellationToken ct = default) =>
        FindAsync(city == null ? place : $"{place}, {CityNames.ForGeocoding(city)}", countryName, ct);

    private async Task<(double Latitude, double Longitude)?> FindAsync(
        string city, string? countryName, CancellationToken ct)
    {
        var key = CacheKey(city, countryName);
        if (key.Length > 300)
            return null;

        var cached = await _db.GeocodedPlaces.FindAsync(new object[] { key }, ct);
        if (cached != null &&
            (cached.Found || cached.LookedUpAt > DateTime.UtcNow.AddDays(-_options.RetryNotFoundDays)))
        {
            return cached.Found ? (cached.Latitude!.Value, cached.Longitude!.Value) : null;
        }

        (double, double)? result;
        try
        {
            await Task.Delay(_options.RequestDelayMs, ct);
            var query = $"search?format=jsonv2&limit=1&q={Uri.EscapeDataString(countryName == null ? city : $"{city}, {countryName}")}";
            var json = await _http.GetStringAsync(query, ct);
            result = ParseFirstResult(json);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException { CancellationToken.IsCancellationRequested: false })
        {
            // Don't cache a failed request: try again next import
            _logger.LogWarning(ex, "Geocoding {City}, {Country} failed", city, countryName);
            return null;
        }

        cached ??= _db.GeocodedPlaces.Add(new GeocodedPlace { Key = key }).Entity;
        cached.Found = result != null;
        cached.Latitude = result?.Item1;
        cached.Longitude = result?.Item2;
        cached.LookedUpAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        return result;
    }

    public static (double, double)? ParseFirstResult(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return null;

        var first = doc.RootElement[0];
        if (!first.TryGetProperty("lat", out var lat) || !first.TryGetProperty("lon", out var lon))
            return null;

        return double.TryParse(lat.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var la) &&
               double.TryParse(lon.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lo)
            ? (la, lo)
            : null;
    }
}

/// <summary>
/// FIDE lists cities the way organizers type them ("Alex", "Elmahala"), which
/// a map search can't always place. Known short forms are swapped for the
/// full name before the lookup.
/// </summary>
public static class CityNames
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["alex"] = "Alexandria",
        ["alexandria"] = "Alexandria",
        ["el iskandaria"] = "Alexandria",
        ["elmahala"] = "El Mahalla El Kubra",
        ["el mahala"] = "El Mahalla El Kubra",
        ["elmahalla"] = "El Mahalla El Kubra",
        ["el mahalla"] = "El Mahalla El Kubra",
        ["mahalla"] = "El Mahalla El Kubra",
        ["mahala"] = "El Mahalla El Kubra",
        ["el mahalla el kubra"] = "El Mahalla El Kubra",
        ["elmansoura"] = "Mansoura",
        ["el mansoura"] = "Mansoura",
        ["mansura"] = "Mansoura",
        ["6 october"] = "6th of October City",
        ["6th october"] = "6th of October City",
        ["6th of october"] = "6th of October City",
        ["october"] = "6th of October City",
        ["sharm"] = "Sharm El Sheikh",
        ["sharm elsheikh"] = "Sharm El Sheikh",
        ["portsaid"] = "Port Said",
        ["elzagazig"] = "Zagazig",
        ["el zagazig"] = "Zagazig",
        ["ismailiya"] = "Ismailia",
        ["el ismailia"] = "Ismailia",
        ["new cairo"] = "New Cairo",
    };

    public static string ForGeocoding(string city)
    {
        var trimmed = System.Text.RegularExpressions.Regex.Replace(city.Trim(), @"[\s\-_.]+", " ");
        return Aliases.TryGetValue(trimmed, out var full) ? full : trimmed;
    }
}
