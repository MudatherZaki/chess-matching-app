using System;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using ChessApp.Backend.Data;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Models;

namespace ChessApp.Backend.Services;

public interface IUserService
{
    Task<UserProfileResponse> GetProfileAsync(Guid userId);
    
    Task<UserPublicProfileResponse> GetPublicProfileAsync(Guid userId);
    
    Task<UserProfileResponse> UpdateProfileAsync(Guid userId, UpdateProfileRequest request);
    
    Task<string> UploadPhotoAsync(Guid userId, Stream fileStream, string contentType);
    
    Task<SetAvailabilityResponse> SetAvailabilityAsync(Guid userId, SetAvailabilityRequest request);
    
    /// <summary>
    /// Players whose beacon is live near a point: the given position, or your
    /// own beacon when none is given.
    /// </summary>
    Task<NearbyUsersResponse> FindNearbyUsersAsync(
        Guid userId, int radiusKm = 10, int limit = 50, double? latitude = null, double? longitude = null);
    
    Task ExpireOldAvailabilityAsync();
}

public class UserService : IUserService
{
    private readonly ApplicationDbContext _dbContext;
    private readonly IPhotoStorageService _photoStorageService;
    private readonly IPublicPlaceService _publicPlaces;
    private readonly ILogger<UserService> _logger;

    public UserService(
        ApplicationDbContext dbContext,
        IPhotoStorageService photoStorageService,
        IPublicPlaceService publicPlaces,
        ILogger<UserService> logger)
    {
        _dbContext = dbContext;
        _photoStorageService = photoStorageService;
        _publicPlaces = publicPlaces;
        _logger = logger;
    }

    public async Task<UserProfileResponse> GetProfileAsync(Guid userId)
    {
        var user = await _dbContext.Users
            .Include(u => u.LinkedAccounts)
            .FirstOrDefaultAsync(u => u.Id == userId);

        if (user == null)
            throw new KeyNotFoundException($"User {userId} not found");

        return MapToProfileResponse(user);
    }

    public async Task<UserPublicProfileResponse> GetPublicProfileAsync(Guid userId)
    {
        var user = await _dbContext.Users
            .Include(u => u.LinkedAccounts)
            .FirstOrDefaultAsync(u => u.Id == userId);

        if (user == null)
            throw new KeyNotFoundException($"User {userId} not found");

        return new UserPublicProfileResponse
        {
            Id = user.Id,
            Username = user.Username,
            FullName = user.FullName,
            PhotoUrl = user.PhotoUrl,
            Bio = user.Bio,
            FideRating = user.FideRating,
            ChessComRating = user.ChessComRating,
            LichessRating = user.LichessRating,
            LinkedAccounts = LinkedAccountMapping.ToDtos(user.LinkedAccounts)
        };
    }

    public async Task<UserProfileResponse> UpdateProfileAsync(Guid userId, UpdateProfileRequest request)
    {
        var user = await _dbContext.Users
            .Include(u => u.LinkedAccounts)
            .FirstOrDefaultAsync(u => u.Id == userId);

        if (user == null)
            throw new KeyNotFoundException($"User {userId} not found");

        if (!string.IsNullOrEmpty(request.FullName))
            user.FullName = request.FullName;

        if (!string.IsNullOrEmpty(request.Bio))
            user.Bio = request.Bio;

        if (!string.IsNullOrEmpty(request.FideId))
            user.FideId = request.FideId;

        if (request.FideRating.HasValue)
        {
            user.FideRating = request.FideRating;
            user.FideRatingUpdatedAt = DateTime.UtcNow;
        }

        user.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("User profile updated: {UserId}", userId);

        return MapToProfileResponse(user);
    }

    public async Task<string> UploadPhotoAsync(Guid userId, Stream fileStream, string contentType)
    {
        var user = await _dbContext.Users.FindAsync(userId);
        if (user == null)
            throw new KeyNotFoundException($"User {userId} not found");

        var photoUrl = await _photoStorageService.UploadAsync(userId, fileStream, contentType);

        user.PhotoUrl = photoUrl;
        user.UpdatedAt = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("Photo uploaded for user: {UserId}", userId);

        return photoUrl;
    }

    public async Task<SetAvailabilityResponse> SetAvailabilityAsync(
        Guid userId, SetAvailabilityRequest request)
    {
        var user = await _dbContext.Users.FindAsync(userId);
        if (user == null)
            throw new KeyNotFoundException($"User {userId} not found");

        PublicPlaceDto? place = null;

        if (request.IsAvailable)
        {
            // Beacons sit at a public place near you, so anyone who quick
            // matches with you meets you somewhere public. Re-check the pick
            // against the places around your GPS position.
            if (string.IsNullOrWhiteSpace(request.PlaceRef))
                throw new InvalidOperationException("Pick the public place you're at to go live");

            var nearby = await _publicPlaces.FindNearbyAsync(request.Latitude, request.Longitude);
            place = nearby.FirstOrDefault(p => p.Ref == request.PlaceRef)
                ?? throw new InvalidOperationException(
                    $"That place isn't a public place within {_publicPlaces.MaxDistanceMeters} m of you. Pick one from the list.");

            user.IsAvailable = true;
            user.Location = GeometryFactory.CreatePoint(new Coordinate(place.Longitude, place.Latitude));
            user.BeaconPlaceName = place.Name;
            user.BeaconPlaceRef = place.Ref;
            user.BeaconPlaceKind = place.Kind;
            user.LastLocationUpdate = DateTime.UtcNow;
            user.AvailabilityExpiresAt = DateTime.UtcNow.AddHours(request.ExpiresInHours);
        }
        else
        {
            TurnOffBeacon(user);
        }

        user.UpdatedAt = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("Availability set for user {UserId}: {IsAvailable}", userId, request.IsAvailable);

        return new SetAvailabilityResponse
        {
            IsAvailable = user.IsAvailable,
            ExpiresAt = user.AvailabilityExpiresAt ?? DateTime.UtcNow,
            Location = new LocationDto
            {
                Latitude = place?.Latitude ?? request.Latitude,
                Longitude = place?.Longitude ?? request.Longitude,
                Address = place?.Name
            },
            Place = place
        };
    }

    /// <summary>Switches a player's beacon off (doesn't save).</summary>
    public static void TurnOffBeacon(User user)
    {
        user.IsAvailable = false;
        user.AvailabilityExpiresAt = null;
        user.BeaconPlaceName = null;
        user.BeaconPlaceRef = null;
        user.BeaconPlaceKind = null;
    }

    private static readonly GeometryFactory GeometryFactory = new(new PrecisionModel(), 4326);

    public async Task<NearbyUsersResponse> FindNearbyUsersAsync(
        Guid userId, int radiusKm = 10, int limit = 50, double? latitude = null, double? longitude = null)
    {
        var currentUser = await _dbContext.Users.FindAsync(userId);
        if (currentUser == null)
            throw new KeyNotFoundException($"User {userId} not found");

        // Search from where you are now when the app sends it, so you can look
        // around before going live yourself
        var center = latitude.HasValue && longitude.HasValue
            ? GeometryFactory.CreatePoint(new Coordinate(longitude.Value, latitude.Value))
            : currentUser.Location
              ?? throw new InvalidOperationException("Turn on location so we can find players near you");

        var radiusMeters = radiusKm * 1000.0;
        var now = DateTime.UtcNow;

        var nearbyUsers = await _dbContext.Users
            .Where(u =>
                u.Id != userId &&
                u.IsActive &&
                u.EmailVerifiedAt != null &&
                u.IsAvailable &&
                u.AvailabilityExpiresAt > now &&
                u.Location != null &&
                u.Location.Distance(center) <= radiusMeters &&
                // Already playing with people right now
                !_dbContext.GatheringMembers.Any(m =>
                    m.UserId == u.Id &&
                    m.Gathering.Status == GatheringStatus.Gathered &&
                    m.Gathering.StartsAt <= now && m.Gathering.EndsAt > now) &&
                !_dbContext.Blocks.Any(b =>
                    (b.BlockerId == userId && b.BlockedId == u.Id) ||
                    (b.BlockerId == u.Id && b.BlockedId == userId)))
            .OrderBy(u => u.Location!.Distance(center))
            .Take(limit)
            .ToListAsync();

        var response = new NearbyUsersResponse
        {
            Center = new LocationDto { Latitude = center.Y, Longitude = center.X }
        };

        foreach (var user in nearbyUsers)
        {
            var distanceKm = Math.Round(GeoDistance.Kilometers(user.Location!, center), 2);

            response.Users.Add(new NearbyUserDto
            {
                Id = user.Id,
                Username = user.Username,
                FullName = user.FullName,
                PhotoUrl = user.PhotoUrl,
                Bio = user.Bio,
                FideRating = user.FideRating,
                ChessComRating = user.ChessComRating,
                LichessRating = user.LichessRating,
                DistanceKm = (decimal)distanceKm,
                AvailableUntil = user.AvailabilityExpiresAt,
                PlaceKind = user.BeaconPlaceKind
            });
        }

        return response;
    }

    public async Task ExpireOldAvailabilityAsync()
    {
        var expiredUsers = await _dbContext.Users
            .Where(u => u.IsAvailable && u.AvailabilityExpiresAt <= DateTime.UtcNow)
            .ToListAsync();

        foreach (var user in expiredUsers)
        {
            TurnOffBeacon(user);
            user.UpdatedAt = DateTime.UtcNow;
        }

        if (expiredUsers.Any())
        {
            await _dbContext.SaveChangesAsync();
            _logger.LogInformation("Expired availability for {Count} users", expiredUsers.Count);
        }
    }

    private UserProfileResponse MapToProfileResponse(User user)
    {
        return new UserProfileResponse
        {
            Id = user.Id,
            Email = user.Email,
            EmailVerified = user.IsEmailVerified,
            Username = user.Username,
            FullName = user.FullName,
            PhotoUrl = user.PhotoUrl,
            Bio = user.Bio,
            IsAvailable = user.IsAvailable,
            AvailabilityExpiresAt = user.AvailabilityExpiresAt,
            BeaconPlaceName = user.IsAvailable ? user.BeaconPlaceName : null,
            FideId = user.FideId,
            FideRating = user.FideRating,
            ChessCom = user.ChessComUsername != null ? new ChessRatingDto
            {
                Username = user.ChessComUsername,
                Url = user.ChessComUrl,
                Rating = user.ChessComRating
            } : null,
            Lichess = user.LichessUsername != null ? new ChessRatingDto
            {
                Username = user.LichessUsername,
                Url = user.LichessUrl,
                Rating = user.LichessRating
            } : null,
            LinkedAccounts = LinkedAccountMapping.ToDtos(user.LinkedAccounts),
            CreatedAt = user.CreatedAt,
            LastLogin = user.LastLogin
        };
    }
}
