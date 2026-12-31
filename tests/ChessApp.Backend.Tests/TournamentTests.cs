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
    public void ParsesCalendarEvent()
    {
        var html = """
            <h2 class="event-title">Prague Open 2027</h2>
            <div class="event-date"><div class="event-image"><img src="./img/start-date.png"></div><h4>8</h4><h5>Jan 2027</h5></div>
            <div class="event-date"><div class="event-image"><img src="./img/end-date.png"></div><h4>15</h4><h5>Jan 2027</h5></div>
            <div class="event-info"><div class="event-info-left">
              <div style="margin-bottom: 20px;">Part of CZECH TOUR 2027.<br />
            &ndash; almost 350 players</div>
              <div class="event-info-row"><div class="event-info-row-left"><h5>Type of event</h5></div>
                <div class="event-info-row-right"><p>Over-the-Board Tournament</p></div><!--event-info-row--></div>
              <div class="event-info-row"><div class="event-info-row-left"><h5>Website</h5></div>
                <div class="event-info-row-right"><a href="https://www.czechtour.net/">https://www.czechtour.net/</a></div><!--event-info-row--></div>
              <div class="event-info-row"><div class="event-info-row-left"><h5>City</h5></div>
                <div class="event-info-row-right"><p>Prague</p></div><!--event-info-row--></div>
              <div class="event-info-row"><div class="event-info-row-left"><h5>Venue</h5></div>
                <div class="event-info-row-right"><p>
            </p></div><!--event-info-row--></div>
              <div class="event-info-row"><div class="event-info-row-left"><h5>Address</h5></div>
                <div class="event-info-row-right"><!-- <p></p> --><p>U Sluncove 14</p></div><!--event-info-row--></div>
            """;

        var ev = FideCalendarClient.ParseEvent("18300", html)!;

        Assert.Equal("Prague Open 2027", ev.Name);
        Assert.Equal(new DateTime(2027, 1, 8), ev.StartsAt);
        Assert.Equal(new DateTime(2027, 1, 15), ev.EndsAt);
        Assert.False(ev.IsOnline);
        Assert.Equal("https://www.czechtour.net/", ev.Website);
        Assert.Equal("Prague", ev.City);
        Assert.Null(ev.Venue);
        Assert.Equal("U Sluncove 14", ev.Address);
        Assert.StartsWith("Part of CZECH TOUR 2027.\n– almost 350 players", ev.Description);
    }

    [Fact]
    public void ParsesCalendarListing()
    {
        var html = "<h3 class=\"calendar-h-name\"><a href=\"calendar.php?id=14939\">Hong Kong Open 2026</a></h3>" +
                   "<div><p class=\"calendar-h-city\">Hong Kong, HKG</p></div>";
        var row = Assert.Single(FideCalendarClient.ParseListing(html));
        Assert.Equal(("14939", "Hong Kong Open 2026", "HKG"), (row.Id, row.Name, row.CountryCode));
    }

    [Theory]
    [InlineData("Nine rounds.\nVenue: Cairo Chess Club, Zamalek.", "Cairo Chess Club, Zamalek")]
    [InlineData("المكان: نادي الجزيرة", "نادي الجزيرة")]
    [InlineData("Prize fund 10,000 EGP", null)]
    public void FindsPlaceInNotes(string notes, string? expected) =>
        Assert.Equal(expected, VenueText.FromNotes(notes));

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
        public int CountryPageCalls { get; private set; }
        public bool CountryPageTimesOut { get; set; }
        public List<string> Asked { get; } = new();

        public Task<IReadOnlyList<FideCountry>> GetCountriesAsync(CancellationToken ct = default)
        {
            CountryPageCalls++;
            if (CountryPageTimesOut)
                throw new TaskCanceledException("timed out");
            return Task.FromResult<IReadOnlyList<FideCountry>>(new[] { new FideCountry("EGY", "Egypt") });
        }

        public Task<IReadOnlyList<FideTournamentRow>> GetTournamentsAsync(string countryCode, CancellationToken ct = default)
        {
            ListCalls++;
            Asked.Add(countryCode);
            return Task.FromResult<IReadOnlyList<FideTournamentRow>>(Rows);
        }

        public Task<FideTournamentDetails?> GetDetailsAsync(string code, CancellationToken ct = default)
        {
            DetailCalls++;
            return Task.FromResult<FideTournamentDetails?>(new FideTournamentDetails("Giza", "EGY", null, null, "Rapid: 10+5"));
        }
    }

    internal sealed class FakeGeocoder : IGeocoder
    {
        public List<string> Places { get; } = new();

        public Task<(double Latitude, double Longitude)?> FindCityAsync(string city, string? countryName, CancellationToken ct = default) =>
            Task.FromResult<(double, double)?>(city == "Nowhere" ? null : (30.0131, 31.2089));

        public Task<(double Latitude, double Longitude)?> FindPlaceAsync(string place, string? city, string? countryName, CancellationToken ct = default)
        {
            Places.Add(place);
            return Task.FromResult<(double, double)?>((30.0500, 31.2400));
        }
    }

    internal sealed class FakeCalendar : IFideCalendarClient
    {
        public List<FideCalendarListing> Listings { get; } = new();
        public Dictionary<string, FideCalendarEvent> Events { get; } = new();
        public int EventCalls { get; private set; }

        public Task<IReadOnlyList<FideCalendarListing>> GetPageAsync(DateTime from, DateTime to, int page, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<FideCalendarListing>>(page == 1 ? Listings : new List<FideCalendarListing>());

        public Task<FideCalendarEvent?> GetEventAsync(string id, CancellationToken ct = default)
        {
            EventCalls++;
            return Task.FromResult(Events.GetValueOrDefault(id));
        }
    }

    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly FakeFide _fide = new();
    private readonly FakeCalendar _calendar = new();
    private readonly FakeGeocoder _geocoder = new();

    private FideImportService Service(params string[] countries) => new(_db, _fide, _calendar, _geocoder,
        Options.Create(new FideOptions { RequestDelayMs = 0, Countries = countries.ToList() }),
        NullLogger<FideImportService>.Instance);

    private static FideCalendarEvent CalendarEvent(string id, string name, DateTime start, string? address = null, string? notes = null, string type = "Over-the-Board Tournament") =>
        new(id, name, start, start.AddDays(3), type, "Standard", notes, "https://club.example/open", "club@example.com",
            "Egypt", "Giza", null, address);

    [Fact]
    public async Task CalendarEvent_FillsInTheMatchingRatedTournament_WithItsVenue()
    {
        _fide.Rows = new() { new("517881", "Giza Classic Chess Championship 2027", "Giza", Day(20), Day(23)) };
        _calendar.Listings.Add(new("900", "Giza Classic Championship 2027", "EGY"));
        _calendar.Events["900"] = CalendarEvent("900", "Giza Classic Championship 2027", Day(20), address: "12 Pyramids St");

        await Service("EGY").ImportAsync();

        var t = Assert.Single(await _db.Tournaments.ToListAsync());
        Assert.Equal("517881", t.ExternalId);
        Assert.Equal("900", t.CalendarId);
        Assert.Equal("12 Pyramids St", t.Address);
        Assert.True(t.LocationIsPrecise);
        Assert.Equal(30.05, t.Location!.Y, 3);
        Assert.Equal("https://club.example/open", t.Website);
        Assert.Equal("club@example.com", t.Contact);
    }

    [Fact]
    public async Task CalendarOnlyEvent_IsAdded_UsesPlaceFromNotes_AndSurvivesTheRatedImport()
    {
        _calendar.Listings.Add(new("901", "Cairo Rapid Festival", "EGY"));
        _calendar.Events["901"] = CalendarEvent("901", "Cairo Rapid Festival", Day(40), notes: "Nine rounds.\nVenue: Cairo Chess Club, Zamalek");
        _calendar.Listings.Add(new("902", "Online Blitz", "EGY"));
        _calendar.Events["902"] = CalendarEvent("902", "Online Blitz", Day(5), type: "Online Tournament");
        _calendar.Listings.Add(new("903", "Prague Open", "CZE"));

        await Service("EGY").ImportAsync();

        var t = Assert.Single(await _db.Tournaments.ToListAsync());
        Assert.Equal("cal:901", t.ExternalId);
        Assert.Equal("Cairo Chess Club, Zamalek", t.Address);
        Assert.Contains("Cairo Chess Club, Zamalek", _geocoder.Places);
        Assert.True(t.LocationIsPrecise);
        Assert.Equal(1, _calendar.EventCalls - 1); // the online one was read, the Czech one never

        // Next day's rated import doesn't treat it as withdrawn
        t.LastSeenAt = DateTime.UtcNow.AddDays(-2);
        await _db.SaveChangesAsync();
        await Service("EGY").ImportAsync();
        Assert.Single(await _db.Tournaments.ToListAsync());
    }

    [Fact]
    public async Task OnlyConfiguredCountries_AreImported_AllMeansEvery()
    {
        await Service("GER").ImportAsync();
        Assert.Equal(new[] { "GER" }, _fide.Asked);

        _fide.Asked.Clear();
        await Service("all").ImportAsync();
        Assert.Equal(2, _fide.CountryPageCalls); // once for GER's name, once for "all" (the fake lists Egypt)
        Assert.Equal(new[] { "EGY" }, _fide.Asked);
    }

    [Fact]
    public async Task Egypt_DoesNotNeedFidesCountryPage()
    {
        _fide.CountryPageTimesOut = true;
        _fide.Rows = new() { new("514672", "30 Arena Chess Academy", "Alex", Day(18), Day(27)) };

        var service = Service("EGY");
        await service.ImportAsync();

        Assert.Equal(0, _fide.CountryPageCalls);
        Assert.False(service.LastRunFailed);
        var t = Assert.Single(await _db.Tournaments.ToListAsync());
        Assert.Equal("Egypt", t.CountryName);
    }

    [Fact]
    public async Task UnknownCountry_StillImports_WhenTheCountryPageTimesOut()
    {
        _fide.CountryPageTimesOut = true;
        await Service("GER").ImportAsync();
        Assert.Equal(new[] { "GER" }, _fide.Asked);
    }

    [Theory]
    [InlineData("Alex", "Alexandria")]
    [InlineData("Elmahala", "El Mahalla El Kubra")]
    [InlineData(" el-mahalla ", "El Mahalla El Kubra")]
    [InlineData("Giza ", "Giza")]
    [InlineData("Hurghada", "Hurghada")]
    public void CityNames_ExpandsFideShortForms(string city, string expected) =>
        Assert.Equal(expected, CityNames.ForGeocoding(city));

    [Fact]
    public void NameSimilarity_IgnoresCaseAndPunctuation()
    {
        Assert.True(FideImportService.NameSimilarity("Giza Classic Chess Championship 2027", "Giza classic championship - 2027") >= 0.5);
        Assert.True(FideImportService.NameSimilarity("Golden Nine Rapid", "Aswan Classic") < 0.2);
    }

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
    public async Task AddingByHand_ReplacesTheImportedCopy()
    {
        var organizer = await AddUserAsync("organizer2", canAdd: true);
        var request = Request("5th Hurghada Open 2027");
        _db.Tournaments.Add(new Tournament
        {
            Id = Guid.NewGuid(), Source = TournamentSource.Fide, ExternalId = "tr:1506172", Name = "5 Hurghada Open 2027",
            StartsAt = request.StartsAt.Date, CreatedAt = DateTime.UtcNow,
            Location = Geometry.CreatePoint(new Coordinate(CairoLon, CairoLat)),
        });
        await _db.SaveChangesAsync();

        await _service.CreateAsync(organizer.Id, request);

        Assert.Null(await _db.Tournaments.FirstOrDefaultAsync(t => t.ExternalId == "tr:1506172"));
    }

    [Fact]
    public async Task FideTournament_AddedFromItsLink_IsListedAsFide_AndEditable()
    {
        var organizer = await AddUserAsync("organizer", canAdd: true);
        var request = Request("30 Arena Chess Academy");
        request.FideEventId = "514672";
        request.Url = null;

        var created = await _service.CreateAsync(organizer.Id, request);

        Assert.Equal("fide", created.Source);
        Assert.True(created.CanEdit);
        Assert.Equal("https://ratings.fide.com/tournament_information.phtml?event=514672", created.Url);
        var stored = await _db.Tournaments.SingleAsync();
        Assert.Equal("514672", stored.ExternalId);
        Assert.True(stored.VenueSetManually);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.CreateAsync(organizer.Id, request));
    }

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
    public async Task Organizer_SetsExactVenueOfFideTournament_AndImportKeepsIt()
    {
        var player = await AddUserAsync("player");
        var organizer = await AddUserAsync("organizer", canAdd: true);
        var fide = AddFide("Giza Open", 30.0131, 31.2089, DateTime.UtcNow.AddDays(5));
        await _db.SaveChangesAsync();

        Assert.True((await _service.GetAsync(organizer.Id, fide.Id)).CanSetVenue);
        Assert.True((await _service.GetAsync(organizer.Id, fide.Id)).LocationIsApproximate);
        Assert.False((await _service.GetAsync(player.Id, fide.Id)).CanSetVenue);
        var venue = new SetTournamentVenueRequest { VenueName = "Golden Nine Academy", Latitude = 30.02, Longitude = 31.21 };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _service.SetVenueAsync(player.Id, fide.Id, venue));

        var updated = await _service.SetVenueAsync(organizer.Id, fide.Id, venue);

        Assert.Equal("Golden Nine Academy", updated.VenueName);
        Assert.False(updated.LocationIsApproximate);
        Assert.True((await _db.Tournaments.FindAsync(fide.Id))!.VenueSetManually);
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
