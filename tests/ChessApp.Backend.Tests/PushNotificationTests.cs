using ChessApp.Backend.Data;
using ChessApp.Backend.Models;
using ChessApp.Backend.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ChessApp.Backend.Tests;

public class PushNotificationTests
{
    private sealed class RecordingSender : IPushSender
    {
        public List<(IReadOnlyList<string> Tokens, PushMessage Message)> Sent { get; } = new();
        public HashSet<string> Gone { get; } = new();

        public bool IsEnabled => true;

        public Task<IReadOnlyCollection<string>> SendAsync(IReadOnlyList<string> tokens, PushMessage message, CancellationToken cancellationToken)
        {
            Sent.Add((tokens, message));
            return Task.FromResult<IReadOnlyCollection<string>>(tokens.Where(Gone.Contains).ToList());
        }
    }

    private readonly ApplicationDbContext _db;
    private readonly RecordingSender _sender = new();
    private readonly PushDispatcher _dispatcher;

    public PushNotificationTests()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new ApplicationDbContext(options);
        _dispatcher = new PushDispatcher(_db, _sender, NullLogger<PushDispatcher>.Instance);
    }

    private async Task<Guid> AddPhoneAsync(string token, string language, Guid? userId = null)
    {
        var id = userId ?? Guid.NewGuid();
        if (userId == null)
            _db.Users.Add(new User { Id = id, Email = $"{token}@example.com", Username = token, PasswordHash = "x" });
        _db.DeviceTokens.Add(new DeviceToken { Id = Guid.NewGuid(), UserId = id, Token = token, Platform = "android", Language = language });
        await _db.SaveChangesAsync();
        return id;
    }

    private static PushNotice JoinRequest(params Guid[] to) => new(
        to,
        PushKind.JoinRequest,
        new Dictionary<string, string> { ["name"] = "Sara", ["venue"] = "Cafe Riche" },
        new Dictionary<string, string> { ["type"] = "join_request" });

    [Fact]
    public async Task Dispatch_WritesEachPhoneInItsOwnLanguage()
    {
        var english = await AddPhoneAsync("en-phone", "en");
        var arabic = await AddPhoneAsync("ar-phone", "ar");

        await _dispatcher.DispatchAsync(JoinRequest(english, arabic), CancellationToken.None);

        Assert.Equal(2, _sender.Sent.Count);
        var en = Assert.Single(_sender.Sent, s => s.Tokens.Contains("en-phone"));
        Assert.Equal("Sara wants to join", en.Message.Title);
        Assert.Equal("Cafe Riche. Tap to approve or decline.", en.Message.Body);
        Assert.Equal(PushChannels.Gatherings, en.Message.ChannelId);
        var ar = Assert.Single(_sender.Sent, s => s.Tokens.Contains("ar-phone"));
        Assert.Equal("طلب انضمام من Sara", ar.Message.Title);
        Assert.Equal("join_request", ar.Message.Data["type"]);
    }

    [Fact]
    public async Task Dispatch_ReachesEveryPhoneOfAUser_AndForgetsDeadOnes()
    {
        var user = await AddPhoneAsync("phone-1", "en");
        await AddPhoneAsync("phone-2", "en", user);
        _sender.Gone.Add("phone-2");

        await _dispatcher.DispatchAsync(JoinRequest(user), CancellationToken.None);

        Assert.Equal(new[] { "phone-1", "phone-2" }, Assert.Single(_sender.Sent).Tokens.OrderBy(t => t));
        Assert.Equal(new[] { "phone-1" }, await _db.DeviceTokens.Select(d => d.Token).ToListAsync());
    }

    [Fact]
    public async Task Dispatch_SendsNothing_ToUsersWithoutPhones()
    {
        await _dispatcher.DispatchAsync(JoinRequest(Guid.NewGuid()), CancellationToken.None);

        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public void Texts_ExistInBothLanguages_ForEveryKind()
    {
        foreach (var kind in Enum.GetValues<PushKind>())
        {
            foreach (var language in PushTexts.Languages)
            {
                var (title, body) = PushTexts.Render(kind, language, new Dictionary<string, string>());
                Assert.False(string.IsNullOrWhiteSpace(title));
                Assert.False(string.IsNullOrWhiteSpace(body));
            }
        }
    }

    [Fact]
    public void Channels_KeepChatAndQuickMatchesSeparate()
    {
        Assert.Equal(PushChannels.Chat, PushChannels.For(PushKind.ChatMessage));
        Assert.Equal(PushChannels.QuickMatch, PushChannels.For(PushKind.QuickMatchRequest));
        Assert.Equal(PushChannels.Gatherings, PushChannels.For(PushKind.JoinApproved));
    }

    [Fact]
    public void Language_FallsBackToEnglish()
    {
        Assert.Equal("ar", PushTexts.NormalizeLanguage("ar-EG"));
        Assert.Equal("en", PushTexts.NormalizeLanguage("fr"));
        Assert.Equal("en", PushTexts.NormalizeLanguage(null));
    }

    [Fact]
    public void Preview_TrimsLongMessages()
    {
        var preview = PushTexts.Preview(new string('a', 500));
        Assert.Equal(181, preview.Length);
        Assert.EndsWith("…", preview);
    }
}
