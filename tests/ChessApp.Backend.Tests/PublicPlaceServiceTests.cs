using ChessApp.Backend.Services;
using Xunit;

namespace ChessApp.Backend.Tests;

public class PublicPlaceServiceTests
{
    private const string OverpassJson = """
    {
      "elements": [
        { "type": "node", "id": 1, "lat": 30.0446, "lon": 31.2358, "tags": { "amenity": "cafe", "name": "Cafe Riche" } },
        { "type": "way", "id": 2, "center": { "lat": 30.0430, "lon": 31.2350 }, "tags": { "leisure": "park", "name": "Azhar Park" } },
        { "type": "node", "id": 3, "lat": 30.0445, "lon": 31.2357, "tags": { "amenity": "cafe" } },
        { "type": "node", "id": 4, "lat": 30.0445, "lon": 31.2357, "tags": { "amenity": "bank", "name": "A bank" } },
        { "type": "node", "id": 1, "lat": 30.0446, "lon": 31.2358, "tags": { "amenity": "cafe", "name": "Cafe Riche" } }
      ]
    }
    """;

    [Fact]
    public void Parse_KeepsNamedPublicPlaces_NearestFirst()
    {
        var places = OverpassPublicPlaceService.Parse(OverpassJson, 30.0444, 31.2357, 150);

        Assert.Equal(new[] { "node/1", "way/2" }, places.Select(p => p.Ref));
        Assert.Equal("Cafe", places[0].Kind);
        Assert.Equal("Park", places[1].Kind);
        Assert.Equal(30.0430, places[1].Latitude);
        Assert.True(places[0].DistanceMeters < places[1].DistanceMeters);
    }

    [Fact]
    public void BuildQuery_SearchesAroundThePoint()
    {
        var query = OverpassPublicPlaceService.BuildQuery(30.0444, 31.2357, 150);

        Assert.Contains("around:150,30.0444,31.2357", query);
        Assert.Contains("\"amenity\"~\"^(cafe|", query);
        Assert.Contains("[\"name\"]", query);
    }
}
