using ChessApp.Backend.Data;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Models;
using ChessApp.Backend.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using Xunit;

namespace ChessApp.Backend.Tests;

public class FideParsingTests
{
    [Fact]
    public void ParsesTournamentList_WithByteOrderMark()
    {
        var json = "\uFEFF{\"data\":[[\"517327\",\"Golden Knight Rapid Chess  C2 2026\",\"Giza\",\"s\",\"2026-12-27\",\"2026-12-28\",\"January 2027\",\"2027-01-01\",\"0\"]," +
                   "[\"514672\",\"30 Arena Chess Academy\",\"Alex\",\"s\",\"2027-01-15\",\"\",\"February 2027\",\"2027-02-01\",\"0\"]]}";

        var rows = FideClient.ParseTournamentList(json);

        Assert.Equal(2, rows.Count);
        Assert.Equal("517327", rows[0].Code);
        Assert.Equal("Golden Knight Rapid Chess C2 2026", rows[0].Name);
        Assert.Equal("Giza", rows[0].City);
        Assert.Equal(new DateTime(2026, 12, 27), rows[0].StartsAt);
        Assert.Equal(new DateTime(2026, 12, 28), rows[0].EndsAt);
        Assert.Null(rows[1].EndsAt);
    }

    [Fact]
    public void EmptyAnswer_IsNoTournaments() =>
        Assert.Empty(FideClient.ParseTournamentList(""));

    [Fact]
    public void ParsesDetailsPage()
    {
        var html = """
            <tr><td  class=info_table_l>City</td><td>&nbsp;Giza</td></tr>
            <tr><td  class=info_table_l>Country</td><td>&nbsp;EGY</td></tr>
            <tr><td  class=info_table_l>Start Date</td><td>&nbsp;2026-12-27</td></tr>
            <tr><td  class=info_table_l>End Date</td><td>&nbsp;2026-12-28</td></tr>
            <tr><td  class=info_table_l>Time Control</td><td>&nbsp;Rapid: 10 minutes for game with 5 seconds delay from move 1</td></tr>
            """;

        var details = FideClient.ParseDetails(html)!;

        Assert.Equal("Giza", details.City);
        Assert.Equal("EGY", details.CountryCode);
        Assert.Equal(new DateTime(2026, 12, 28), details.EndsAt);
        Assert.Equal("Rapid: 10 minutes for game with 5 seconds delay from move 1", details.TimeControl);
    }

    [Fact]
    public void ParsesCountryList()
    {
        var html = "<select id=\"select_country\"><option value=\"all\">Select country</option>" +
                   "<option value=\"EGY\" >Egypt</option><option value=\"CIV\" >C&ocirc;te d'Ivoire</option></select>";

        var countries = FideClient.ParseCountries(html);

        Assert.Equal(new[] { "EGY", "CIV" }, countries.Select(c => c.Code));
        Assert.Equal("Egypt", countries[0].Name);
        Assert.Equal("Côte d'Ivoire", countries[1].Name);
    }

    [Fact]
    public void ParsesNominatimAnswer()
    {
        Assert.Equal((30.0131, 31.2089), NominatimGeocoder.ParseFirstResult("[{\"lat\":\"30.0131\",\"lon\":\"31.2089\"}]"));
        Assert.Null(NominatimGeocoder.ParseFirstResult("[]"));
    }
}

public class FideImportTests
{
    private sealed class FakeFide : IFideClient
    {
        public List<FideTournamentRow> Rows { get; set; } = new();
        public int ListCalls { get; private set; }
        public int DetailCalls { get; private set; }

        public Task<IReadOnlyList<FideCountry>> GetCountriesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<FideCountry>>(new[] { new FideCountry("EGY", "Egypt") });

        public Task<IReadOnlyList<FideTournamentRow>> GetTournamentsAsync(string countryCode, CancellationToken ct = default)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyList<FideTournamentRow>>(Rows);
        }

        public Task<FideTournamentDetails?> GetDetailsAsync(string code, CancellationToken ct = default)
        {
            DetailCalls++;
            return Task.FromResult<FideTournamentDetails?>(new FideTournamentDetails("Giza", "EGY", null, null, "Rapid: 10+5"));
        }
    }

    private sealed class FakeGeocoder : IGeocoder
    {
        public Task<(double Latitude, double Longitude)?> FindCityAsync(string city, string? countryName, CancellationToken ct = default) =>
            Task.FromResult<(double, double)?>(city == "Nowhere" ? null : (30.0131, 31.2089));
    }

    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly FakeFide _fide = new();

    private FideImportService Service() => new(_db, _fide, new FakeGeocoder(),
        Options.Create(new FideOptions { RequestDelayMs = 0 }), NullLogger<FideImportService>.Instance);

    private static DateTime Day(int offset) => DateTime.UtcNow.Date.AddDays(offset);

    [Fact]
    public async Task ImportsUpcomingAndOngoing_SkipsFinished()
    {
        _fide.Rows = new()
        {
            new("1", "Finished Open", "Cairo", Day(-10), Day(-5)),
            new("2", "Ongoing Rapid", "Giza", Day(-1), Day(1)),
            new("3", "Next Month Classic", "Nowhere", Day(30), null),
        };

        await Service().ImportAsync();

        var all = await _db.Tournaments.OrderBy(t => t.ExternalId).ToListAsync();
        Assert.Equal(new[] { "2", "3" }, all.Select(t => t.ExternalId));
        Assert.All(all, t => Assert.Equal(TournamentSource.Fide, t.Source));
        Assert.Equal("Rapid: 10+5", all[0].TimeControl);
        Assert.NotNull(all[0].Location);
        Assert.Null(all[1].Location); // city not found: kept, but not on the map
        Assert.Equal("Egypt", all[0].CountryName);
        Assert.Contains("event=2", all[0].Url);
    }

    [Fact]
    public async Task SecondImportTheSameDay_DoesNothing()
    {
        _fide.Rows = new() { new("2", "Ongoing Rapid", "Giza", Day(-1), Day(1)) };

        await Service().ImportAsync();
        await Service().ImportAsync();

        Assert.Equal(1, _fide.ListCalls);
    }

    [Fact]
    public async Task NextDay_UpdatesWithoutRereadingDetails_AndDropsWithdrawn()
    {
        _fide.Rows = new()
        {
            new("2", "Ongoing Rapid", "Giza", Day(-1), Day(1)),
            new("3", "Next Month Classic", "Giza", Day(30), null),
        };
        await Service().ImportAsync();
        foreach (var t in _db.Tournaments) t.LastSeenAt = DateTime.UtcNow.AddDays(-2);
        await _db.SaveChangesAsync();

        _fide.Rows = new() { new("2", "Ongoing Rapid (renamed)", "Giza", Day(-1), Day(1)) };
        await Service().ImportAsync();

        var only = Assert.Single(await _db.Tournaments.ToListAsync());
        Assert.Equal("Ongoing Rapid (renamed)", only.Name);
        Assert.Equal(2, _fide.DetailCalls); // one per tournament, only the first time
    }
}

public class TournamentServiceTests
{
    private static readonly GeometryFactory Geometry = new(new PrecisionModel(), 4326);
    private const double CairoLat = 30.0444, CairoLon = 31.2357;

    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly TournamentService _service;

    public TournamentServiceTests()
    {
        var admins = new AdminAccess(Options.Create(new AdminOptions { Emails = "Boss@example.com, other@example.com" }));
        _service = new TournamentService(_db, admins, NullLogger<TournamentService>.Instance);
    }

    private async Task<User> AddUserAsync(string username, bool canAdd = false)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = $"{username}@example.com",
            Username = username,
            PasswordHash = "x",
            EmailVerifiedAt = DateTime.UtcNow,
            CanAddTournaments = canAdd,
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
    }

    private static SaveTournamentRequest Request(string name = "Friday Café Blitz", double lat = CairoLat, double lon = CairoLon) => new()
    {
        Name = name,
        VenueName = "Café Riche",
        Latitude = lat,
        Longitude = lon,
        StartsAt = DateTime.UtcNow.AddDays(3),
        TimeControl = "Blitz 5+3",
        Url = "https://instagram.com/p/abc",
    };

    [Fact]
    public async Task OrdinaryUser_CannotAdd()
    {
        var user = await AddUserAsync("player");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.CreateAsync(user.Id, Request()));
        Assert.False((await _service.GetPermissionsAsync(user.Id)).CanAddTournaments);
    }

    [Fact]
    public async Task AdminGrantsPermission_ThenUserCanAddAndEditTheirOwn()
    {
        var admin = await AddUserAsync("boss");
        var organizer = await AddUserAsync("organizer");

        var perms = await _service.GetPermissionsAsync(admin.Id);
        Assert.True(perms.IsAdmin);
        Assert.True(perms.CanAddTournaments);

        await _service.SetPermissionAsync(admin.Id, organizer.Id, true);
        var created = await _service.CreateAsync(organizer.Id, Request());

        Assert.Equal("friendly", created.Source);
        Assert.True(created.CanEdit);
        Assert.Equal("organizer", created.CreatedByUsername);

        var updated = await _service.UpdateAsync(organizer.Id, created.Id, Request("Saturday Blitz"));
        Assert.Equal("Saturday Blitz", updated.Name);

        // Listed among organizers when an admin looks without searching
        var organizers = await _service.SearchUsersAsync(admin.Id, null);
        Assert.Equal("organizer", Assert.Single(organizers.Users).Username);

        // Permission taken away: can no longer change it
        await _service.SetPermissionAsync(admin.Id, organizer.Id, false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.DeleteAsync(organizer.Id, created.Id));
        // An admin still can
        await _service.DeleteAsync(admin.Id, created.Id);
        Assert.Empty(_db.Tournaments);
    }

    [Fact]
    public async Task OnlyAdmins_ManagePermissions()
    {
        var organizer = await AddUserAsync("organizer", canAdd: true);
        var other = await AddUserAsync("other_player");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.SetPermissionAsync(organizer.Id, other.Id, true));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.SearchUsersAsync(organizer.Id, "other"));
    }

    [Fact]
    public async Task SomeoneElsesTournament_CannotBeChanged()
    {
        var a = await AddUserAsync("organizer_a", canAdd: true);
        var b = await AddUserAsync("organizer_b", canAdd: true);
        var created = await _service.CreateAsync(a.Id, Request());

        Assert.False((await _service.GetAsync(b.Id, created.Id)).CanEdit);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.UpdateAsync(b.Id, created.Id, Request("Mine now")));
    }

    [Fact]
    public async Task FideTournaments_AreNotEditable_EvenByAdmins()
    {
        var admin = await AddUserAsync("boss");
        var fide = AddFide("FIDE Open", CairoLat, CairoLon, DateTime.UtcNow.AddDays(5));
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.DeleteAsync(admin.Id, fide.Id));
    }

    [Fact]
    public async Task Nearby_FiltersByDistanceDateAndSource_SoonestFirst()
    {
        var me = await AddUserAsync("player");
        var organizer = await AddUserAsync("organizer", canAdd: true);

        AddFide("Giza Open", 30.0131, 31.2089, DateTime.UtcNow.AddDays(10));           // ~3 km
        AddFide("Alexandria Classic", 31.2001, 29.9187, DateTime.UtcNow.AddDays(2));   // ~180 km
        AddFide("Finished Cup", 30.05, 31.24, DateTime.UtcNow.AddDays(-10), DateTime.UtcNow.AddDays(-9));
        await _db.SaveChangesAsync();
        await _service.CreateAsync(organizer.Id, Request("Café Blitz"));

        var near = await _service.GetNearbyAsync(me.Id, CairoLat, CairoLon, 50, null);
        Assert.Equal(new[] { "Café Blitz", "Giza Open" }, near.Tournaments.Select(t => t.Name));

        var wide = await _service.GetNearbyAsync(me.Id, CairoLat, CairoLon, 300, "fide");
        Assert.Equal(new[] { "Alexandria Classic", "Giza Open" }, wide.Tournaments.Select(t => t.Name));
        Assert.All(wide.Tournaments, t => Assert.True(t.LocationIsApproximate));
        Assert.InRange(wide.Tournaments[0].DistanceKm!.Value, 150, 200);

        var friendly = await _service.GetNearbyAsync(me.Id, CairoLat, CairoLon, 300, "friendly");
        Assert.Equal("Café Blitz", Assert.Single(friendly.Tournaments).Name);
    }

    private Tournament AddFide(string name, double lat, double lon, DateTime start, DateTime? end = null)
    {
        var t = new Tournament
        {
            Id = Guid.NewGuid(),
            Source = TournamentSource.Fide,
            ExternalId = Guid.NewGuid().ToString("N")[..6],
            Name = name,
            Location = Geometry.CreatePoint(new Coordinate(lon, lat)),
            StartsAt = start,
            EndsAt = end,
        };
        _db.Tournaments.Add(t);
        return t;
    }
}
