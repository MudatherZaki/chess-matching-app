using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;

namespace ChessApp.Backend.Services;

public class PushOptions
{
    public FirebaseOptions Firebase { get; set; } = new();
}

public class FirebaseOptions
{
    // The Firebase project's service account key: the whole JSON file's
    // contents. Leave empty to turn push notifications off.
    public string ServiceAccountJson { get; set; } = "";
}

/// <summary>Sends push notifications through Firebase Cloud Messaging.</summary>
public class FcmPushSender : IPushSender
{
    // FCM takes at most 500 tokens in one multicast
    private const int BatchSize = 500;

    private readonly FirebaseMessaging _messaging;
    private readonly ILogger<FcmPushSender> _logger;

    public FcmPushSender(string serviceAccountJson, ILogger<FcmPushSender> logger)
    {
        var credential = CredentialFactory
            .FromJson<ServiceAccountCredential>(serviceAccountJson)
            .ToGoogleCredential();
        var app = FirebaseApp.Create(new AppOptions { Credential = credential }, "blitzmate-push");
        _messaging = FirebaseMessaging.GetMessaging(app);
        _logger = logger;
    }

    public bool IsEnabled => true;

    public async Task<IReadOnlyCollection<string>> SendAsync(IReadOnlyList<string> tokens, PushMessage message, CancellationToken cancellationToken)
    {
        var dead = new List<string>();
        foreach (var batch in tokens.Chunk(BatchSize))
        {
            var multicast = new MulticastMessage
            {
                // The app sends registration tokens (getToken), not installation IDs
#pragma warning disable CS0618
                Tokens = batch,
#pragma warning restore CS0618
                Notification = new Notification { Title = message.Title, Body = message.Body },
                Data = message.Data,
                Android = new AndroidConfig
                {
                    Priority = Priority.High,
                    TimeToLive = message.TimeToLive,
                    Notification = new AndroidNotification
                    {
                        ChannelId = message.ChannelId,
                        Tag = message.Tag,
                        Icon = "ic_notification",
                        Color = "#1FF28A"
                    }
                },
                // For when iPhones can get pushes (needs the paid Apple program)
                Apns = new ApnsConfig
                {
                    Aps = new Aps { Sound = "default", ThreadId = message.Tag }
                }
            };

            var response = await _messaging.SendEachForMulticastAsync(multicast, cancellationToken);
            for (var i = 0; i < response.Responses.Count; i++)
            {
                var result = response.Responses[i];
                if (result.IsSuccess)
                    continue;

                var code = result.Exception?.MessagingErrorCode;
                if (code is MessagingErrorCode.Unregistered or MessagingErrorCode.SenderIdMismatch)
                    dead.Add(batch[i]);
                else
                    _logger.LogWarning(result.Exception, "Push notification not delivered ({Code})", code);
            }
        }
        return dead;
    }
}
