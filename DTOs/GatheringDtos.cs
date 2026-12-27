namespace ChessApp.Backend.DTOs;

public class CreateGatheringRequest
{
    public string VenueName { get; set; } = null!;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public DateTime StartsAt { get; set; }
    public DateTime EndsAt { get; set; }
    public string? Note { get; set; }
    // Boards the host is bringing
    public int BoardCount { get; set; }
}

public class JoinGatheringRequest
{
    public string? Message { get; set; }
    // Boards the joiner will bring
    public int BoardCount { get; set; }
}

public class UpdateMyBoardsRequest
{
    public int BoardCount { get; set; }
}

/// <summary>
/// A person in or asking to join a gathering, with what helps others judge
/// their level. No game results: the app doesn't track games.
/// </summary>
public class GatheringPersonDto
{
    public Guid Id { get; set; }
    public string Username { get; set; } = null!;
    public string? FullName { get; set; }
    public string? PhotoUrl { get; set; }
    // Boards they're bringing to this gathering (or will bring, on a join request)
    public int BoardCount { get; set; }
    public int? FideRating { get; set; }
    public int? ChessComRating { get; set; }
    public int? LichessRating { get; set; }
}

public class GatheringDto
{
    public Guid Id { get; set; }
    public GatheringPersonDto Host { get; set; } = null!;
    public string Status { get; set; } = null!;
    public DateTime StartsAt { get; set; }
    public DateTime EndsAt { get; set; }
    public string? Note { get; set; }

    // Members see the venue and its exact point; everyone else sees only a
    // rounded area and a rounded distance.
    public string? VenueName { get; set; }
    public LocationDto? Location { get; set; }
    public LocationDto ApproximateLocation { get; set; } = null!;
    public decimal? DistanceKm { get; set; }

    public List<GatheringPersonDto> Members { get; set; } = new();
    public int MemberCount => Members.Count;
    // Sum of the boards approved members are bringing; pending requests don't count
    public int BoardCount => Members.Sum(m => m.BoardCount);
    // Players outnumber twice the boards, so it could use another board
    public bool ShortOnBoards => ChessApp.Backend.Models.Gathering.IsShortOnBoards(MemberCount, BoardCount);

    public bool IsMember { get; set; }
    public bool IsHost { get; set; }

    // The caller's own pending request, if any
    public Guid? MyPendingRequestId { get; set; }
    // Its planned end passed with people still playing, so it stayed open.
    // EndsAt is then just the next "still playing?" check, not a real end.
    public bool KeptOpen { get; set; }
    // You've been asked "still playing?" and haven't answered yet
    public bool AskedIfStillPlaying { get; set; }
    // People you've already reviewed for this gathering (only filled in on the detail view)
    public List<Guid> ReviewedByMe { get; set; } = new();
    // When the latest chat message was sent (members only, detail view only)
    public DateTime? LastMessageAt { get; set; }
    // When the latest chat message you've seen was sent (members only, detail view only)
    public DateTime? MyChatReadUpTo { get; set; }

    public DateTime CreatedAt { get; set; }
}

public class GatheringsResponse
{
    public List<GatheringDto> Gatherings { get; set; } = new();
    public int Count => Gatherings.Count;
}

public class JoinRequestDto
{
    public Guid Id { get; set; }
    public Guid GatheringId { get; set; }
    public GatheringPersonDto Requester { get; set; } = null!;
    public string? Message { get; set; }
    public string Status { get; set; } = null!;
    public DateTime ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class JoinRequestsResponse
{
    public List<JoinRequestDto> Requests { get; set; } = new();
    public int Count => Requests.Count;
}

public class SendGatheringMessageRequest
{
    public string Body { get; set; } = null!;
}

public class GatheringMessageDto
{
    public Guid Id { get; set; }
    public Guid GatheringId { get; set; }
    public GatheringPersonDto Sender { get; set; } = null!;
    public string Body { get; set; } = null!;
    public DateTime CreatedAt { get; set; }
}

public class GatheringMessagesResponse
{
    // Oldest first, so a page can be shown as is
    public List<GatheringMessageDto> Messages { get; set; } = new();
    public int Count => Messages.Count;
    // Whether there are older messages before this page
    public bool HasMore { get; set; }
    // Whether the caller can still post (the gathering is active)
    public bool CanSend { get; set; }
    // How far each member has received and read, for delivered/read ticks
    public List<ChatReceiptDto> Receipts { get; set; } = new();
}

public class ChatReceiptDto
{
    public GatheringPersonDto Member { get; set; } = null!;
    public DateTime? DeliveredUpTo { get; set; }
    public DateTime? ReadUpTo { get; set; }
}

/// <summary>
/// Moves your receipts forward: pass the createdAt of the newest message that
/// reached you and/or that you've seen. Reading implies delivery.
/// </summary>
public class UpdateChatReceiptRequest
{
    public DateTime? DeliveredUpTo { get; set; }
    public DateTime? ReadUpTo { get; set; }
}

public class StillPlayingRequest
{
    public bool StillPlaying { get; set; }
}
