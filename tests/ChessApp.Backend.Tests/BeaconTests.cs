using ChessApp.Backend.Data;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Models;
using ChessApp.Backend.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using Xunit;

namespace ChessApp.Backend.Tests;

public class BeaconTests
{
    private static readonly GeometryFactory Geometry = new(new PrecisionModel(), 4326);

    private sealed class FakePlaces : IPublicPlaceService
    {
        public int MaxDistanceMeters => 150;

        public Task<List<PublicPlaceDto>> FindNearbyAsync(double latitude, double longitude, CancellationToken ct = default) =>
            Task.FromResult(new List<PublicPlaceDto>
            {
                new() { Ref = "node/1", Name = "Cafe Riche", Kind = "Cafe", Latitude = 30.0446, Longitude = 31.2358, DistanceMeters = 25 }
            });
    }

    private readonly ApplicationDbContext _db;
    private readonly UserService _users;

    public BeaconTests()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new ApplicationDbContext(options);
        _users = new UserService(_db, null!, new FakePlaces(), NullLogger<UserService>.Instance);
    }

    private async Task<User> AddUserAsync(string username)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = $"{username}@example.com",
            Username = username,
            PasswordHash = "x",
            EmailVerifiedAt = DateTime.UtcNow
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
    }

    private static SetAvailabilityRequest GoLive(string? placeRef) => new()
    {
        IsAvailable = true,
        Latitude = 30.0444,
        Longitude = 31.2357,
        ExpiresInHours = 2,
        PlaceRef = placeRef
    };

    [Fact]
    public async Task GoingLive_SitsTheBeaconAtThePublicPlace()
    {
        var me = await AddUserAsync("me");

        var response = await _users.SetAvailabilityAsync(me.Id, GoLive("node/1"));

        Assert.Equal("Cafe Riche", response.Place!.Name);
        var stored = (await _db.Users.FindAsync(me.Id))!;
        Assert.True(stored.IsAvailable);
        Assert.Equal("Cafe Riche", stored.BeaconPlaceName);
        Assert.Equal(30.0446, stored.Location!.Y);
        Assert.Equal(31.2358, stored.Location.X);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("node/999")]
    public async Task GoingLive_WithoutANearbyPublicPlace_IsRefused(string? placeRef)
    {
        var me = await AddUserAsync("me");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _users.SetAvailabilityAsync(me.Id, GoLive(placeRef)));
        Assert.False((await _db.Users.FindAsync(me.Id))!.IsAvailable);
    }

    [Fact]
    public async Task GoingOffline_ClearsThePlace()
    {
        var me = await AddUserAsync("me");
        await _users.SetAvailabilityAsync(me.Id, GoLive("node/1"));

        await _users.SetAvailabilityAsync(me.Id, new SetAvailabilityRequest { IsAvailable = false });

        var stored = (await _db.Users.FindAsync(me.Id))!;
        Assert.False(stored.IsAvailable);
        Assert.Null(stored.BeaconPlaceName);
    }

    [Fact]
    public async Task Nearby_WorksFromYourPosition_WithoutYourOwnBeacon()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        await _users.SetAvailabilityAsync(them.Id, GoLive("node/1"));

        var nearby = await _users.FindNearbyUsersAsync(me.Id, 5, 50, 30.0444, 31.2357);

        var found = Assert.Single(nearby.Users);
        Assert.Equal(them.Id, found.Id);
        Assert.Equal("Cafe", found.PlaceKind);
        Assert.Equal(30.0444, nearby.Center.Latitude);
    }

    [Fact]
    public async Task Nearby_LeavesOutPeopleAlreadyPlaying()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        await _users.SetAvailabilityAsync(them.Id, GoLive("node/1"));
        var now = DateTime.UtcNow;
        var gathering = new Gathering
        {
            Id = Guid.NewGuid(),
            HostId = them.Id,
            VenueName = "Cafe Riche",
            Location = Geometry.CreatePoint(new Coordinate(31.2358, 30.0446)),
            StartsAt = now.AddMinutes(-10),
            EndsAt = now.AddHours(1),
            Status = GatheringStatus.Gathered
        };
        gathering.Members.Add(new GatheringMember { GatheringId = gathering.Id, UserId = them.Id });
        _db.Gatherings.Add(gathering);
        await _db.SaveChangesAsync();

        var nearby = await _users.FindNearbyUsersAsync(me.Id, 5, 50, 30.0444, 31.2357);

        Assert.Empty(nearby.Users);
    }

    [Fact]
    public async Task Nearby_WithNoPositionAndNoBeacon_SaysToTurnOnLocation()
    {
        var me = await AddUserAsync("me");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _users.FindNearbyUsersAsync(me.Id));
    }
}
