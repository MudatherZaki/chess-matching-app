using System.Globalization;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using ChessApp.Backend.Data;
using ChessApp.Backend.Models;

namespace ChessApp.Backend.Services;

public enum PushKind
{
    // Someone asked to join a gathering you're in
    JoinRequest,
    // A member approved your request to join
    JoinApproved,
    // Someone new got into a gathering you're in
    MemberJoined,
    // A new message in a gathering's chat
    ChatMessage,
    // A player near you wants to play right now
    QuickMatchRequest,
    // The player you asked accepted: you're in a gathering together
    QuickMatchAccepted,
    // A gathering you're in starts soon
    GatheringStartsSoon,
    // The host called off a gathering you're in
    GatheringCancelled,
    // A gathering you're in has been going a while: still playing?
    StillPlayingCheck
}

/// <summary>
/// A push notification for some users. Args fill in its text, which is written
/// per device in that device's language; Data goes to the app as-is so tapping
/// the notice can open the right screen.
/// </summary>
public record PushNotice(
    IReadOnlyCollection<Guid> UserIds,
    PushKind Kind,
    IReadOnlyDictionary<string, string> Args,
    IReadOnlyDictionary<string, string> Data)
{
    // How long it's worth delivering, for things that go stale (quick matches)
    public TimeSpan? TimeToLive { get; init; }

    // Notices with the same tag replace each other on the phone (one per chat)
    public string? Tag { get; init; }
}

/// <summary>
/// Hands notices to a background worker so a request never waits on Firebase.
/// Like the live (SignalR) events, pushes are best effort.
/// </summary>
public interface IPushQueue
{
    void Enqueue(PushNotice notice);
}

public class PushQueue : IPushQueue
{
    private readonly Channel<PushNotice> _channel = Channel.CreateUnbounded<PushNotice>(
        new UnboundedChannelOptions { SingleReader = true });

    public ChannelReader<PushNotice> Reader => _channel.Reader;

    public void Enqueue(PushNotice notice)
    {
        if (notice.UserIds.Count > 0)
            _channel.Writer.TryWrite(notice);
    }
}

/// <summary>What one phone shows for a notice.</summary>
public class PushMessage
{
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public IReadOnlyDictionary<string, string> Data { get; init; } = new Dictionary<string, string>();
    // Android notification channel, so people can mute chat but keep requests
    public string ChannelId { get; init; } = PushChannels.Gatherings;
    public string? Tag { get; init; }
    public TimeSpan? TimeToLive { get; init; }
}

public static class PushChannels
{
    // Must match the channels the app creates (MainApplication.kt)
    public const string Gatherings = "gatherings";
    public const string Chat = "chat";
    public const string QuickMatch = "quick_match";

    public static string For(PushKind kind) => kind switch
    {
        PushKind.ChatMessage => Chat,
        PushKind.QuickMatchRequest or PushKind.QuickMatchAccepted => QuickMatch,
        _ => Gatherings
    };
}

/// <summary>Delivers messages to phones. Returns the tokens that no longer work.</summary>
public interface IPushSender
{
    bool IsEnabled { get; }

    Task<IReadOnlyCollection<string>> SendAsync(IReadOnlyList<string> tokens, PushMessage message, CancellationToken cancellationToken);
}

/// <summary>Used when Firebase isn't set up: nothing is sent.</summary>
public class DisabledPushSender : IPushSender
{
    public bool IsEnabled => false;

    public Task<IReadOnlyCollection<string>> SendAsync(IReadOnlyList<string> tokens, PushMessage message, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyCollection<string>>(Array.Empty<string>());
}

/// <summary>
/// The text of each notice, in English and Arabic. Arabic avoids verbs that
/// would need to know the other person's gender.
/// </summary>
public static class PushTexts
{
    private static readonly Dictionary<PushKind, (string Title, string Body)> English = new()
    {
        [PushKind.JoinRequest] = ("{name} wants to join", "{venue}. Tap to approve or decline."),
        [PushKind.JoinApproved] = ("You're in!", "Your request to join {venue} was approved."),
        [PushKind.MemberJoined] = ("New player at {venue}", "{name} is in."),
        [PushKind.ChatMessage] = ("{name} · {venue}", "{text}"),
        [PushKind.QuickMatchRequest] = ("{name} wants to play now", "Quick match, {distance} km away. Answer within 2 minutes."),
        [PushKind.QuickMatchAccepted] = ("Quick match accepted", "You're in a gathering with {name}. Open the app to see where to meet."),
        [PushKind.GatheringStartsSoon] = ("Starting soon", "{venue} starts soon. See you there!"),
        [PushKind.GatheringCancelled] = ("Gathering cancelled", "The host called off {venue}."),
        [PushKind.StillPlayingCheck] = ("Still playing?", "You've been at {venue} a while. Tap to say if you're still playing.")
    };

    private static readonly Dictionary<PushKind, (string Title, string Body)> Arabic = new()
    {
        [PushKind.JoinRequest] = ("طلب انضمام من {name}", "{venue}. اضغط للقبول أو الرفض."),
        [PushKind.JoinApproved] = ("تم قبولك!", "تمت الموافقة على طلبك للانضمام إلى {venue}."),
        [PushKind.MemberJoined] = ("لاعب جديد في {venue}", "{name} معكم الآن."),
        [PushKind.ChatMessage] = ("{name} · {venue}", "{text}"),
        [PushKind.QuickMatchRequest] = ("دعوة للعب الآن من {name}", "مباراة سريعة على بعد {distance} كم. رد خلال دقيقتين."),
        [PushKind.QuickMatchAccepted] = ("تم قبول المباراة السريعة", "أنت الآن في تجمع مع {name}. افتح التطبيق لترى مكان اللقاء."),
        [PushKind.GatheringStartsSoon] = ("يبدأ قريبًا", "تجمع {venue} يبدأ قريبًا. نراكم هناك!"),
        [PushKind.GatheringCancelled] = ("تم إلغاء التجمع", "تم إلغاء تجمع {venue}."),
        [PushKind.StillPlayingCheck] = ("هل ما زلت تلعب؟", "مر وقت على تجمع {venue}. اضغط لتخبرنا إن كنت ما زلت تلعب.")
    };

    public static IReadOnlyCollection<string> Languages => new[] { "en", "ar" };

    public static string NormalizeLanguage(string? language) =>
        language != null && language.StartsWith("ar", StringComparison.OrdinalIgnoreCase) ? "ar" : "en";

    public static (string Title, string Body) Render(PushKind kind, string language, IReadOnlyDictionary<string, string> args)
    {
        var (title, body) = (NormalizeLanguage(language) == "ar" ? Arabic : English)[kind];
        return (Fill(title, args), Fill(body, args));
    }

    private static string Fill(string template, IReadOnlyDictionary<string, string> args)
    {
        foreach (var (key, value) in args)
            template = template.Replace("{" + key + "}", value);
        return template;
    }

    /// <summary>How a person is named in a notice: their name, else @username.</summary>
    public static string NameOf(User user) =>
        string.IsNullOrWhiteSpace(user.FullName) ? $"@{user.Username}" : user.FullName.Trim();

    public static string Distance(decimal km) => km.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>Keeps a chat preview short enough for a notification.</summary>
    public static string Preview(string text, int max = 180) =>
        text.Length <= max ? text : text[..max].TrimEnd() + "…";
}

/// <summary>
/// Turns a notice into messages: finds the users' phones, writes the text in
/// each phone's language, sends, and forgets phones Firebase says are gone.
/// </summary>
public class PushDispatcher
{
    private readonly ApplicationDbContext _dbContext;
    private readonly IPushSender _sender;
    private readonly ILogger<PushDispatcher> _logger;

    public PushDispatcher(ApplicationDbContext dbContext, IPushSender sender, ILogger<PushDispatcher> logger)
    {
        _dbContext = dbContext;
        _sender = sender;
        _logger = logger;
    }

    public async Task DispatchAsync(PushNotice notice, CancellationToken cancellationToken)
    {
        if (!_sender.IsEnabled)
            return;

        var userIds = notice.UserIds.Distinct().ToList();
        var devices = await _dbContext.DeviceTokens
            .Where(d => userIds.Contains(d.UserId))
            .Select(d => new { d.Token, d.Language })
            .ToListAsync(cancellationToken);
        if (devices.Count == 0)
            return;

        var dead = new List<string>();
        foreach (var group in devices.GroupBy(d => PushTexts.NormalizeLanguage(d.Language)))
        {
            var (title, body) = PushTexts.Render(notice.Kind, group.Key, notice.Args);
            var message = new PushMessage
            {
                Title = title,
                Body = body,
                Data = notice.Data,
                ChannelId = PushChannels.For(notice.Kind),
                Tag = notice.Tag,
                TimeToLive = notice.TimeToLive
            };
            dead.AddRange(await _sender.SendAsync(group.Select(d => d.Token).ToList(), message, cancellationToken));
        }

        if (dead.Count > 0)
        {
            var gone = await _dbContext.DeviceTokens.Where(d => dead.Contains(d.Token)).ToListAsync(cancellationToken);
            _dbContext.DeviceTokens.RemoveRange(gone);
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Forgot {Count} phones that no longer take notifications", dead.Count);
        }
    }
}

public class PushDispatchWorker : BackgroundService
{
    private readonly PushQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PushDispatchWorker> _logger;

    public PushDispatchWorker(PushQueue queue, IServiceScopeFactory scopeFactory, ILogger<PushDispatchWorker> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var notice in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<PushDispatcher>().DispatchAsync(notice, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Failed to send {Kind} push notification", notice.Kind);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down
        }
    }
}
