using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using ChessApp.Backend.DTOs;

namespace ChessApp.Backend.Services;

public class PublicPlaceOptions
{
    // OpenStreetMap's Overpass API. Free, no key; swap for a self-hosted or
    // commercial instance if traffic grows.
    public string OverpassUrl { get; set; } = "https://overpass-api.de/api/interpreter";

    public string UserAgent { get; set; } = "BlitzMate/0.1";

    // How far from your GPS position a beacon's public place may be
    public int MaxDistanceMeters { get; set; } = 150;
}

/// <summary>Thrown when the place lookup service can't be reached.</summary>
public class PublicPlaceLookupException : Exception
{
    public PublicPlaceLookupException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Finds named public places (cafes, parks, libraries, malls, chess clubs...)
/// around a point. Beacons must be dropped at one of these, so strangers who
/// quick match always meet somewhere public.
/// </summary>
public interface IPublicPlaceService
{
    int MaxDistanceMeters { get; }

    /// <summary>Public places within MaxDistanceMeters of the point, nearest first.</summary>
    Task<List<PublicPlaceDto>> FindNearbyAsync(double latitude, double longitude, CancellationToken ct = default);
}

public class OverpassPublicPlaceService : IPublicPlaceService
{
    // OSM tag -> values that count as a public place, and the label shown for each
    internal static readonly Dictionary<string, Dictionary<string, string>> PublicTags = new()
    {
        ["amenity"] = new()
        {
            ["cafe"] = "Cafe",
            ["restaurant"] = "Restaurant",
            ["fast_food"] = "Fast food",
            ["food_court"] = "Food court",
            ["library"] = "Library",
            ["community_centre"] = "Community centre",
            ["arts_centre"] = "Arts centre",
            ["social_centre"] = "Social centre",
            ["university"] = "University",
            ["college"] = "College",
            ["marketplace"] = "Market",
        },
        ["leisure"] = new()
        {
            ["park"] = "Park",
            ["garden"] = "Garden",
        },
        ["shop"] = new()
        {
            ["mall"] = "Mall",
        },
        ["club"] = new()
        {
            ["chess"] = "Chess club",
        },
        ["office"] = new()
        {
            ["coworking"] = "Coworking space",
        },
    };

    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly IMemoryCache _cache;
    private readonly PublicPlaceOptions _options;
    private readonly ILogger<OverpassPublicPlaceService> _logger;

    public OverpassPublicPlaceService(
        HttpClient http,
        IMemoryCache cache,
        IOptions<PublicPlaceOptions> options,
        ILogger<OverpassPublicPlaceService> logger)
    {
        _http = http;
        _cache = cache;
        _options = options.Value;
        _logger = logger;
    }

    public int MaxDistanceMeters => _options.MaxDistanceMeters;

    public async Task<List<PublicPlaceDto>> FindNearbyAsync(double latitude, double longitude, CancellationToken ct = default)
    {
        // ~10 m grid, so the list a phone was shown and the server's re-check
        // a moment later come from the same lookup
        var lat = Math.Round(latitude, 4);
        var lon = Math.Round(longitude, 4);
        var key = $"public-places:{lat.ToString(CultureInfo.InvariantCulture)}:{lon.ToString(CultureInfo.InvariantCulture)}";

        if (_cache.TryGetValue(key, out List<PublicPlaceDto>? cached) && cached != null)
            return cached;

        var query = BuildQuery(lat, lon, _options.MaxDistanceMeters);

        string json;
        try
        {
            using var response = await _http.PostAsync(
                _options.OverpassUrl,
                new FormUrlEncodedContent(new Dictionary<string, string> { ["data"] = query }),
                ct);
            response.EnsureSuccessStatusCode();
            json = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Public place lookup failed");
            throw new PublicPlaceLookupException("Couldn't look up public places right now. Try again in a minute.", ex);
        }

        var places = Parse(json, lat, lon, _options.MaxDistanceMeters);
        _cache.Set(key, places, CacheFor);
        return places;
    }

    internal static string BuildQuery(double latitude, double longitude, int radiusMeters)
    {
        var around = string.Create(CultureInfo.InvariantCulture, $"around:{radiusMeters},{latitude},{longitude}");
        var parts = PublicTags.Select(tag =>
            $"nwr({around})[\"{tag.Key}\"~\"^({string.Join("|", tag.Value.Keys)})$\"][\"name\"];");
        return $"[out:json][timeout:10];({string.Join("", parts)});out center tags 60;";
    }

    internal static List<PublicPlaceDto> Parse(string json, double latitude, double longitude, int radiusMeters)
    {
        using var doc = JsonDocument.Parse(json);
        var places = new List<PublicPlaceDto>();
        if (!doc.RootElement.TryGetProperty("elements", out var elements))
            return places;

        var here = new NetTopologySuite.Geometries.Point(longitude, latitude);

        foreach (var element in elements.EnumerateArray())
        {
            if (!element.TryGetProperty("tags", out var tags) ||
                !tags.TryGetProperty("name", out var nameProp) ||
                string.IsNullOrWhiteSpace(nameProp.GetString()))
                continue;

            var kind = KindOf(tags);
            if (kind == null)
                continue;

            double lat, lon;
            if (element.TryGetProperty("lat", out var latProp) && element.TryGetProperty("lon", out var lonProp))
            {
                lat = latProp.GetDouble();
                lon = lonProp.GetDouble();
            }
            else if (element.TryGetProperty("center", out var center))
            {
                lat = center.GetProperty("lat").GetDouble();
                lon = center.GetProperty("lon").GetDouble();
            }
            else
            {
                continue;
            }

            var distanceMeters = GeoDistance.Kilometers(here, new NetTopologySuite.Geometries.Point(lon, lat)) * 1000;

            places.Add(new PublicPlaceDto
            {
                Ref = $"{element.GetProperty("type").GetString()}/{element.GetProperty("id").GetInt64()}",
                Name = nameProp.GetString()!.Trim(),
                Kind = kind,
                Latitude = lat,
                Longitude = lon,
                // A big park's centre can be further than the radius even when
                // you're standing inside it
                DistanceMeters = (int)Math.Round(distanceMeters)
            });
        }

        return places
            .GroupBy(p => p.Ref)
            .Select(g => g.First())
            .OrderBy(p => p.DistanceMeters)
            .ToList();
    }

    private static string? KindOf(JsonElement tags)
    {
        foreach (var (key, values) in PublicTags)
        {
            if (tags.TryGetProperty(key, out var value) &&
                value.GetString() is { } v &&
                values.TryGetValue(v, out var label))
                return label;
        }
        return null;
    }
}
