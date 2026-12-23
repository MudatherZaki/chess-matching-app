using ChessApp.Backend.Validators;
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

    private readonly ApplicationDbContext _db;
    private readonly UserService _users;

    public BeaconTests()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new ApplicationDbContext(options);
        _users = new UserService(_db, null!, NullLogger<UserService>.Instance);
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

    private static SetAvailabilityRequest GoLive() => new()
    {
        IsAvailable = true,
        Latitude = 30.0446,
        Longitude = 31.2358,
        ExpiresInHours = 2
    };

    [Fact]
    public async Task GoingLive_PutsTheBeaconWhereYouAre()
    {
        var me = await AddUserAsync("me");

        await _users.SetAvailabilityAsync(me.Id, GoLive());

        var stored = (await _db.Users.FindAsync(me.Id))!;
        Assert.True(stored.IsAvailable);
        Assert.Equal(30.0446, stored.Location!.Y);
        Assert.Equal(31.2358, stored.Location.X);
    }

    [Fact]
    public async Task ExpiresInMinutes_SetsACustomBeaconLength()
    {
        var me = await AddUserAsync("me");
        var request = GoLive();
        request.ExpiresInMinutes = 95;

        var before = DateTime.UtcNow;
        await _users.SetAvailabilityAsync(me.Id, request);

        var stored = (await _db.Users.FindAsync(me.Id))!;
        var length = stored.AvailabilityExpiresAt!.Value - before;
        Assert.InRange(length.TotalMinutes, 94.9, 95.5);
    }

    [Theory]
    [InlineData(14, false)]
    [InlineData(15, true)]
    [InlineData(1440, true)]
    [InlineData(1441, false)]
    public void ExpiresInMinutes_MustBeBetween15MinutesAndADay(int minutes, bool valid)
    {
        var request = GoLive();
        request.ExpiresInMinutes = minutes;

        var result = new SetAvailabilityRequestValidator().Validate(request);

        Assert.Equal(valid, result.IsValid);
    }

    [Fact]
    public async Task ExpiredBeacons_AreTurnedOff_AndReported()
    {
        var me = await AddUserAsync("me");
        var other = await AddUserAsync("other");
        await _users.SetAvailabilityAsync(me.Id, GoLive());
        await _users.SetAvailabilityAsync(other.Id, GoLive());
        (await _db.Users.FindAsync(me.Id))!.AvailabilityExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await _db.SaveChangesAsync();

        var off = await _users.ExpireOldAvailabilityAsync();

        Assert.Equal(new[] { me.Id }, off);
        Assert.False((await _db.Users.FindAsync(me.Id))!.IsAvailable);
        Assert.True((await _db.Users.FindAsync(other.Id))!.IsAvailable);
    }

    [Fact]
    public async Task GoingOffline_TurnsTheBeaconOff()
    {
        var me = await AddUserAsync("me");
        await _users.SetAvailabilityAsync(me.Id, GoLive());

        await _users.SetAvailabilityAsync(me.Id, new SetAvailabilityRequest { IsAvailable = false });

        var stored = (await _db.Users.FindAsync(me.Id))!;
        Assert.False(stored.IsAvailable);
        Assert.Null(stored.AvailabilityExpiresAt);
    }

    [Fact]
    public async Task Nearby_WorksFromYourPosition_WithoutYourOwnBeacon()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        await _users.SetAvailabilityAsync(them.Id, GoLive());

        var nearby = await _users.FindNearbyUsersAsync(me.Id, 5, 50, 30.0444, 31.2357);

        var found = Assert.Single(nearby.Users);
        Assert.Equal(them.Id, found.Id);
        Assert.Equal(30.0444, nearby.Center.Latitude);
    }

    [Fact]
    public async Task Nearby_LeavesOutPeopleAlreadyPlaying()
    {
        var me = await AddUserAsync("me");
        var them = await AddUserAsync("them");
        await _users.SetAvailabilityAsync(them.Id, GoLive());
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
