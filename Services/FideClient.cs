using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChessApp.Backend.Services;

public class FideOptions
{
    public const string Section = "Tournaments:Fide";

    public bool Enabled { get; set; } = true;
    public string BaseUrl { get; set; } = "https://ratings.fide.com/";
    // FIDE's pages answer scripts that don't look like a browser with an empty page
    public string UserAgent { get; set; } =
        "Mozilla/5.0 (compatible; BlitzMate/0.1; chess tournament listing)";
    // FIDE federation codes to import (EGY, GER, ...). appsettings.json sets
    // EGY; "ALL" (or an empty list) imports every federation. On Render:
    // Tournaments__Fide__Countries__0=EGY, Tournaments__Fide__Countries__1=SUD, ...
    public List<string> Countries { get; set; } = new();
    public int ImportIntervalHours { get; set; } = 24;
    // Pause between requests to FIDE, to be gentle with their site
    public int RequestDelayMs { get; set; } = 1000;
}

public record FideCountry(string Code, string Name);

public record FideTournamentRow(
    string Code, string Name, string? City, DateTime? StartsAt, DateTime? EndsAt);

public record FideTournamentDetails(
    string? City, string? CountryCode, DateTime? StartsAt, DateTime? EndsAt, string? TimeControl);

public interface IFideClient
{
    Task<IReadOnlyList<FideCountry>> GetCountriesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<FideTournamentRow>> GetTournamentsAsync(string countryCode, CancellationToken ct = default);
    Task<FideTournamentDetails?> GetDetailsAsync(string code, CancellationToken ct = default);
}

/// <summary>
/// Reads FIDE's public list of rated tournaments (ratings.fide.com). FIDE has
/// no official API: the "Rated tournaments" page loads its table from
/// a_tournaments.php as JSON, and each tournament has an information page.
/// The list per federation includes tournaments that are registered but
/// haven't started yet.
/// </summary>
public class FideClient : IFideClient
{
    private readonly HttpClient _http;

    public FideClient(HttpClient http)
    {
        _http = http;
    }

    public async Task<IReadOnlyList<FideCountry>> GetCountriesAsync(CancellationToken ct = default) =>
        ParseCountries(await GetStringAsync("rated_tournaments.phtml", ct));

    public async Task<IReadOnlyList<FideTournamentRow>> GetTournamentsAsync(string countryCode, CancellationToken ct = default) =>
        ParseTournamentList(await GetStringAsync($"a_tournaments.php?country={Uri.EscapeDataString(countryCode)}", ct));

    public async Task<FideTournamentDetails?> GetDetailsAsync(string code, CancellationToken ct = default) =>
        ParseDetails(await GetStringAsync($"tournament_information.phtml?event={Uri.EscapeDataString(code)}", ct));

    private async Task<string> GetStringAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Referrer = new Uri(_http.BaseAddress!, "rated_tournaments.phtml");
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    // <select id="select_country"><option value="EGY" >Egypt</option>...
    private static readonly Regex CountryOption =
        new(@"<option value=""([A-Z]{3})""[^>]*>([^<]+)</option>", RegexOptions.Compiled);

    public static IReadOnlyList<FideCountry> ParseCountries(string html)
    {
        var countries = new List<FideCountry>();
        var seen = new HashSet<string>();
        foreach (Match m in CountryOption.Matches(html))
        {
            var code = m.Groups[1].Value;
            if (seen.Add(code))
                countries.Add(new FideCountry(code, WebUtility.HtmlDecode(m.Groups[2].Value).Trim()));
        }
        return countries;
    }

    // {"data":[["517327","Golden Knight Rapid Chess C2 2026","Giza","s","2026-12-27","2026-12-28",
    //           "January 2027","2027-01-01","0"], ...]}  (code, name, city, system, start, end, ...)
    public static IReadOnlyList<FideTournamentRow> ParseTournamentList(string json)
    {
        json = json.TrimStart('\uFEFF').Trim();
        if (json.Length == 0)
            return Array.Empty<FideTournamentRow>();

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return Array.Empty<FideTournamentRow>();

        var rows = new List<FideTournamentRow>();
        foreach (var row in data.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 6)
                continue;

            var code = Text(row[0]);
            var name = Text(row[1]);
            if (code == null || name == null)
                continue;

            rows.Add(new FideTournamentRow(code, CleanName(name), Text(row[2]), Date(Text(row[4])), Date(Text(row[5]))));
        }
        return rows;
    }

    // <tr><td  class=info_table_l>Time Control</td><td>&nbsp;Rapid: 10 minutes ...</td></tr>
    private static readonly Regex InfoRow = new(
        @"<td\s+class=""?info_table_l""?>\s*([^<]+?)\s*</td>\s*<td[^>]*>(.*?)</td>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    public static FideTournamentDetails? ParseDetails(string html)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in InfoRow.Matches(html))
        {
            var value = WebUtility.HtmlDecode(Regex.Replace(m.Groups[2].Value, "<[^>]+>", " "));
            value = Regex.Replace(value, @"\s+", " ").Trim();
            fields.TryAdd(m.Groups[1].Value.Trim(), value);
        }

        if (fields.Count == 0)
            return null;

        string? Field(string key) =>
            fields.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

        return new FideTournamentDetails(
            Field("City"),
            Field("Country"),
            Date(Field("Start Date")),
            Date(Field("End Date")),
            Field("Time Control"));
    }

    private static string? Text(JsonElement e)
    {
        var s = e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString();
        s = s == null ? null : WebUtility.HtmlDecode(s).Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static string CleanName(string name) => Regex.Replace(name, @"\s+", " ").Trim();

    private static DateTime? Date(string? s) =>
        DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc)
            : null;
}
