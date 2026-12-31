using ChessApp.Backend.Data;
using ChessApp.Backend.Models;
using ChessApp.Backend.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChessApp.Backend.Tests;

public class TourneyRadarTests
{
    private sealed class FakeClient : ITourneyRadarClient
    {
        public List<TourneyRadarEvent> Events { get; set; } = new();
        public bool Fails { get; set; }
        public int Calls { get; private set; }

        public Task<IReadOnlyList<TourneyRadarEvent>> GetUpcomingAsync(string countryCode, CancellationToken ct = default)
        {
            Calls++;
            if (Fails)
                throw new HttpRequestException("down");
            return Task.FromResult<IReadOnlyList<TourneyRadarEvent>>(Events);
        }
    }

    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly FakeClient _client = new();

    private TourneyRadarImportService Service() => new(_db, _client,
        Options.Create(new TourneyRadarOptions { Countries = new() { "EG" } }),
        NullLogger<TourneyRadarImportService>.Instance);

    private static DateTime Day(int offset) => DateTime.UtcNow.Date.AddDays(offset);

    private static TourneyRadarEvent Event(string id, string name, string? city, int startDay, bool fide = false,
        string? timeControl = null, string? location = null) =>
        new(id, name, city, location ?? city, "Egypt", "EG", 27.2579, 33.8116, "Classical", Day(startDay), Day(startDay + 8),
            fide, timeControl, null, $"https://chess-results.com/tnr{id}.aspx?lan=1", "https://hurghada-open.com/", null);

    [Fact]
    public async Task ImportsUsableEvents_SkipsOnesWithoutACity_AndTests()
    {
        _client.Events = new()
        {
            Event("1506172", "5 Hurghada Open 2027", "Hurghada", 16, fide: true, timeControl: "Time control (Standard) 90+30"),
            Event("1563737", "Alex Games chess tournament", "Alexandria", 15),
            Event("1563892", "Rapid Friday under 2000", "Egypt", 1),
            Event("1145494", "test open", "Cairo", 1),
        };

        Assert.Equal(2, await Service().ImportAsync());

        var all = await _db.Tournaments.OrderBy(t => t.Name).ToListAsync();
        Assert.Equal(new[] { "5 Hurghada Open 2027", "Alex Games chess tournament" }, all.Select(t => t.Name));
        var hurghada = all[0];
        Assert.Equal(TournamentSource.Fide, hurghada.Source);
        Assert.Equal("tr:1506172", hurghada.ExternalId);
        Assert.Equal("Standard: 90+30", hurghada.TimeControl);
        Assert.Equal("https://chess-results.com/tnr1506172.aspx?lan=1", hurghada.Url);
        Assert.Equal("https://hurghada-open.com/", hurghada.Website);
        Assert.False(hurghada.LocationIsPrecise);
        Assert.Equal(TournamentSource.Friendly, all[1].Source);
    }

    [Fact]
    public async Task RunsOncePerInterval_AndDropsWithdrawnOnes()
    {
        _client.Events = new() { Event("1", "Alex Games East", "Alexandria", 3), Event("2", "Alex Games West", "Alexandria", 5) };
        await Service().ImportAsync();
        await Service().ImportAsync();
        Assert.Equal(1, _client.Calls);

        (await _db.ImportStates.SingleAsync()).LastRunAt = DateTime.UtcNow.AddDays(-2);
        await _db.SaveChangesAsync();
        _client.Events = new() { Event("1", "Alex Games East", "Alexandria", 3) };
        await Service().ImportAsync();

        Assert.Equal("Alex Games East", (await _db.Tournaments.SingleAsync()).Name);
    }

    [Fact]
    public async Task WhenTheApiIsDown_KeepsWhatItHas_AndTriesAgainNextTime()
    {
        _client.Events = new() { Event("1", "Alex Games East", "Alexandria", 3) };
        await Service().ImportAsync();
        (await _db.ImportStates.SingleAsync()).LastRunAt = DateTime.UtcNow.AddDays(-2);
        await _db.SaveChangesAsync();

        _client.Fails = true;
        await Service().ImportAsync();
        await Service().ImportAsync();

        Assert.Single(await _db.Tournaments.ToListAsync());
        Assert.Equal(3, _client.Calls);
    }

    [Fact]
    public async Task OneAddedByHand_WinsOverTheImportedCopy()
    {
        _db.Tournaments.Add(new Tournament
        {
            Id = Guid.NewGuid(), Source = TournamentSource.Fide, ExternalId = "517000", Name = "5th Hurghada Open 2027",
            StartsAt = Day(16), CreatedById = Guid.NewGuid(), CreatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();
        _client.Events = new() { Event("1506172", "5 Hurghada Open 2027", "Hurghada", 16, fide: true) };

        await Service().ImportAsync();

        Assert.Equal("517000", (await _db.Tournaments.SingleAsync()).ExternalId);
    }
}
