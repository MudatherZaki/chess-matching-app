namespace ChessApp.Backend.Services;

public static class SearchRules
{
    // Largest search radius for nearby players and gatherings. Players pick
    // their own radius in the app (a slider), up to this. Quick matches use
    // the same limit, so anyone you can see you can also ask.
    public const int MaxRadiusKm = 1000;
}

public static class BeaconRules
{
    // A beacon can stay on from 15 minutes up to a full day
    public const int MinMinutes = 15;
    public const int MaxMinutes = 24 * 60;
}
