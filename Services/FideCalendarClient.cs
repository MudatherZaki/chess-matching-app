using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace ChessApp.Backend.Services;

public record FideCalendarListing(string Id, string Name, string? CountryCode);

public record FideCalendarEvent(
    string Id,
    string Name,
    DateTime? StartsAt,
    DateTime? EndsAt,
    string? EventType,
    string? TimeControl,
    string? Description,
    string? Website,
    string? Email,
    string? CountryName,
    string? City,
    string? Venue,
    string? Address)
{
    public bool IsOnline => EventType?.Contains("online", StringComparison.OrdinalIgnoreCase) == true;
}

public interface IFideCalendarClient
{
    /// <summary>Events on FIDE's calendar between two dates, one page at a time.</summary>
    Task<IReadOnlyList<FideCalendarListing>> GetPageAsync(DateTime from, DateTime to, int page, CancellationToken ct = default);
    Task<FideCalendarEvent?> GetEventAsync(string id, CancellationToken ct = default);
}

/// <summary>
/// Reads FIDE's public events calendar (calendar.fide.com). Organizers add
/// their events there themselves, with the venue's address, a website, an
/// email and a description, so it is far more detailed than the rated
/// tournaments list, but it only has the events whose organizers chose to.
/// </summary>
public class FideCalendarClient : IFideCalendarClient
{
    public const string BaseUrl = "https://calendar.fide.com/";

    private readonly HttpClient _http;

    public FideCalendarClient(HttpClient http)
    {
        _http = http;
    }

    public static string EventUrl(string id) => $"{BaseUrl}calendar.php?id={Uri.EscapeDataString(id)}";

    public async Task<IReadOnlyList<FideCalendarListing>> GetPageAsync(
        DateTime from, DateTime to, int page, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "calendar_server.php")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["country"] = "all",
                ["name_filter"] = "",
                ["event_type"] = "all",
                ["time_control"] = "all",
                ["page"] = page.ToString(CultureInfo.InvariantCulture),
                ["from_date"] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["to_date"] = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["show"] = "table",
            })
        };
        AddHeaders(request);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return ParseListing(await response.Content.ReadAsStringAsync(ct));
    }

    public async Task<FideCalendarEvent?> GetEventAsync(string id, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"calendar_server.php?id={Uri.EscapeDataString(id)}&preview=0");
        AddHeaders(request);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return ParseEvent(id, await response.Content.ReadAsStringAsync(ct));
    }

    private void AddHeaders(HttpRequestMessage request)
    {
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Referrer = new Uri(_http.BaseAddress!, "calendar.php");
    }

    // <h3 class="calendar-h-name"><a href="calendar.php?id=14939">Hong Kong International Open 2026</a></h3>
    // ... <p class="calendar-h-city">Hong Kong, HKG</p>
    private static readonly Regex ListingRow = new(
        @"calendar\.php\?id=(\d+)"">([^<]*)</a>.*?calendar-h-city"">([^<]*)<",
        RegexOptions.Compiled | RegexOptions.Singleline);

    public static IReadOnlyList<FideCalendarListing> ParseListing(string html)
    {
        var list = new List<FideCalendarListing>();
        foreach (Match m in ListingRow.Matches(html))
        {
            var place = WebUtility.HtmlDecode(m.Groups[3].Value).Trim();
            var code = place.Split(',').Last().Trim();
            list.Add(new FideCalendarListing(
                m.Groups[1].Value,
                Clean(m.Groups[2].Value)!,
                Regex.IsMatch(code, "^[A-Z]{3}$") ? code : null));
        }
        return list;
    }

    private static readonly Regex Title = new(@"<h2 class=""event-title"">(.*?)</h2>", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex DateBox = new(@"<div class=""event-date"">.*?<h4>\s*(\d{1,2})\s*</h4>\s*<h5>\s*([A-Za-z]{3,9} \d{4})\s*</h5>",
        RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex DescriptionBlock = new(@"<div class=""event-info-left"">\s*<div[^>]*>(.*?)</div>",
        RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex InfoRow = new(
        @"<div class=""event-info-row-left"">\s*<h5>([^<]+)</h5>\s*</div>\s*<div class=""event-info-row-right[^""]*"">(.*?)<!--event-info-row-->",
        RegexOptions.Compiled | RegexOptions.Singleline);

    public static FideCalendarEvent? ParseEvent(string id, string html)
    {
        var title = Title.Match(html);
        if (!title.Success)
            return null;

        var dates = DateBox.Matches(html).Select(m => Date(m.Groups[1].Value, m.Groups[2].Value)).ToList();

        var rows = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in InfoRow.Matches(html))
        {
            // Drop commented-out markup (<!-- <p></p> -->) before reading the text
            var value = Regex.Replace(m.Groups[2].Value, "<!--.*?-->", "", RegexOptions.Singleline);
            var text = Clean(value);
            if (text != null)
                rows.TryAdd(m.Groups[1].Value.Trim(), text);
        }

        string? Row(string key) => rows.TryGetValue(key, out var v) ? v : null;

        var description = DescriptionBlock.Match(html);
        return new FideCalendarEvent(
            id,
            Clean(title.Groups[1].Value)!,
            dates.ElementAtOrDefault(0),
            dates.ElementAtOrDefault(1),
            Row("Type of event"),
            Row("Time control"),
            description.Success ? Clean(description.Groups[1].Value, keepLines: true) : null,
            Row("Website"),
            Row("E-mail"),
            Row("Country"),
            Row("City"),
            Row("Venue"),
            Row("Address"));
    }

    private static DateTime? Date(string day, string monthYear) =>
        DateTime.TryParseExact($"{day} {monthYear}", new[] { "d MMM yyyy", "d MMMM yyyy" },
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc)
            : null;

    private static string? Clean(string html, bool keepLines = false)
    {
        // Line breaks in the markup are just spacing; <br> is a real one
        var s = Regex.Replace(html, @"\s*\r?\n\s*", " ");
        s = Regex.Replace(s, @"\s*<br\s*/?>\s*", "\n", RegexOptions.IgnoreCase);
        s = WebUtility.HtmlDecode(Regex.Replace(s, "<[^>]+>", " "));
        s = keepLines
            ? string.Join("\n", s.Split('\n').Select(l => Regex.Replace(l, @"[ \t\u00A0]+", " ").Trim())).Trim()
            : Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length == 0 ? null : s;
    }
}

/// <summary>Finds a place written in a tournament's notes ("Venue: Cairo Chess Club").</summary>
public static class VenueText
{
    private static readonly Regex Labelled = new(
        @"^\s*(?:venue|location|place|address|playing hall|المكان|العنوان|مكان اللعب|مكان البطولة)\s*[:：\-–]\s*(.{3,200})$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    public static string? FromNotes(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
            return null;
        var m = Labelled.Match(notes);
        return m.Success ? m.Groups[1].Value.Trim().TrimEnd('.', ',') : null;
    }
}
