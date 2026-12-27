using NetTopologySuite.Geometries;

namespace ChessApp.Backend.Models;

/// <summary>
/// A meetup someone hosts so people nearby can come and play. The app only
/// arranges who meets where and when; it never tracks the games played.
/// </summary>
public class Gathering
{
    public Guid Id { get; set; }

    public Guid HostId { get; set; }
    public virtual User Host { get; set; } = null!;

    // Where: a named venue and its exact point. Only members see the exact point.
    public string VenueName { get; set; } = null!;
    public Point Location { get; set; } = null!;

    // When
    public DateTime StartsAt { get; set; }
    public DateTime EndsAt { get; set; }

    public string? Note { get; set; }

    public GatheringStatus Status { get; set; } = GatheringStatus.Open;
    public DateTime? EndedAt { get; set; }

    // When members were reminded that it's about to start (push notification)
    public DateTime? StartReminderSentAt { get; set; }

    // Gatherings with players in them don't end on their own at EndsAt: they
    // stay open while people keep playing. Every few hours (StillPlayingOptions)
    // members are asked whether they're still playing. This is when they were
    // last asked; the next check is due one interval after it (or after StartsAt).
    public DateTime? StillPlayingAskedAt { get; set; }

    // Set when the planned end passed with players still in it, so it was kept
    // open. EndsAt then moves along to the next "still playing?" check.
    public DateTime? KeptOpenSince { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public virtual List<GatheringMember> Members { get; set; } = new();
    public virtual List<JoinRequest> JoinRequests { get; set; } = new();

    public bool IsActive => Status is GatheringStatus.Open or GatheringStatus.Gathered;

    public int BoardCount => Members.Sum(m => m.BoardCount);

    /// <summary>
    /// Two players share a board, so a gathering could use another one once
    /// players outnumber twice its boards.
    /// </summary>
    public static bool IsShortOnBoards(int players, int boards) => players > boards * 2;
}

public class GatheringMember
{
    public Guid GatheringId { get; set; }
    public virtual Gathering Gathering { get; set; } = null!;

    public Guid UserId { get; set; }
    public virtual User User { get; set; } = null!;

    public DateTime JoinedAt { get; set; } = DateTime.UtcNow;

    // How many boards this person is bringing to this gathering. It's per
    // gathering because someone may have a board on them one day and not the next.
    public int BoardCount { get; set; }

    // Chat receipts: the createdAt of the newest message that reached one of
    // their devices, and of the newest one they've seen. Both only move forward.
    public DateTime? ChatDeliveredUpTo { get; set; }
    public DateTime? ChatReadUpTo { get; set; }

    // When they last answered "still playing". If it's before the gathering's
    // StillPlayingAskedAt, they haven't answered the latest check yet.
    public DateTime? StillPlayingAt { get; set; }
}

/// <summary>
/// A request to join a gathering. One approval from any current member is
/// enough. It is declined only when every member has rejected it, and it
/// expires if nobody approves in time.
/// </summary>
public class JoinRequest
{
    public Guid Id { get; set; }

    public Guid GatheringId { get; set; }
    public virtual Gathering Gathering { get; set; } = null!;

    public Guid RequesterId { get; set; }
    public virtual User Requester { get; set; } = null!;

    public string? Message { get; set; }

    // Boards they say they'll bring. Counts toward the gathering only once approved.
    public int BoardCount { get; set; }

    public JoinRequestStatus Status { get; set; } = JoinRequestStatus.Pending;
    public DateTime ExpiresAt { get; set; }

    // Who approved it, when approved
    public Guid? ApprovedById { get; set; }
    public DateTime? RespondedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public virtual List<JoinRequestRejection> Rejections { get; set; } = new();
}

/// <summary>
/// One member's "no" to a join request. Members never see who said no.
/// </summary>
public class JoinRequestRejection
{
    public Guid JoinRequestId { get; set; }
    public virtual JoinRequest JoinRequest { get; set; } = null!;

    public Guid UserId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A chat message between the members of a gathering. Only members can read
/// the chat, and they can post only while the gathering is active.
/// </summary>
public class GatheringMessage
{
    public Guid Id { get; set; }

    public Guid GatheringId { get; set; }
    public virtual Gathering Gathering { get; set; } = null!;

    public Guid SenderId { get; set; }
    public virtual User Sender { get; set; } = null!;

    public string Body { get; set; } = null!;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
