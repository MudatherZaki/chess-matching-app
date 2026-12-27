namespace ChessApp.Backend.Services;

/// <summary>
/// Gatherings with players in them stay open past their planned end while
/// people keep playing. Every <see cref="CheckEvery"/> (counted from the start)
/// each member is asked "still playing?". Saying no takes them out of the
/// gathering, and so does not answering within <see cref="RemoveUnansweredAfter"/>;
/// once fewer than two would be left playing, it ends.
/// Bound from the "Gatherings:StillPlaying" config section, so on Render e.g.
/// Gatherings__StillPlaying__RemoveUnansweredAfter=01:00:00.
/// </summary>
public class StillPlayingOptions
{
    public const string Section = "Gatherings:StillPlaying";

    public TimeSpan CheckEvery { get; set; } = TimeSpan.FromHours(6);

    /// <summary>
    /// How long members get to answer before they're treated as done, so a
    /// gathering nobody answers for closes. Null keeps silent members in.
    /// </summary>
    public TimeSpan? RemoveUnansweredAfter { get; set; } = TimeSpan.FromHours(2);
}
