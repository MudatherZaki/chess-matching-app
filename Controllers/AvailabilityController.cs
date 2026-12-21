using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Services;

namespace ChessApp.Backend.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize(Policy = EmailVerifiedRequirement.PolicyName)]
public class AvailabilityController : ControllerBase
{
    private readonly IUserService _userService;
    private readonly IPublicPlaceService _publicPlaces;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly ILogger<AvailabilityController> _logger;

    public AvailabilityController(
        IUserService userService,
        IPublicPlaceService publicPlaces,
        IHubContext<NotificationHub> hubContext,
        ILogger<AvailabilityController> logger)
    {
        _userService = userService;
        _publicPlaces = publicPlaces;
        _hubContext = hubContext;
        _logger = logger;
    }

    /// <summary>
    /// Public places (cafes, parks, libraries...) close enough to drop a beacon at
    /// </summary>
    [HttpGet("places")]
    [ProducesResponseType(typeof(PublicPlacesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetPlaces([FromQuery] double latitude, [FromQuery] double longitude)
    {
        if (latitude is < -90 or > 90 || longitude is < -180 or > 180)
            return BadRequest(new ErrorResponse { Error = "ValidationError", Message = "Invalid coordinates" });

        try
        {
            var places = await _publicPlaces.FindNearbyAsync(latitude, longitude, HttpContext.RequestAborted);
            return Ok(new PublicPlacesResponse { Places = places, RadiusMeters = _publicPlaces.MaxDistanceMeters });
        }
        catch (PublicPlaceLookupException ex)
        {
            return StatusCode(503, new ErrorResponse { Error = "PlacesUnavailable", Message = ex.Message });
        }
    }

    /// <summary>
    /// Set user availability with location
    /// </summary>
    [HttpPost("set")]
    [ProducesResponseType(typeof(SetAvailabilityResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> SetAvailability([FromBody] SetAvailabilityRequest request)
    {
        try
        {
            var userId = GetUserId();
            var response = await _userService.SetAvailabilityAsync(userId, request);

            // Broadcast to all connected clients. Never include coordinates here:
            // every connected user receives this, wherever they are.
            await NotificationHub.BroadcastAvailabilityChange(_hubContext,
                new UserAvailabilityChangedPayload
                {
                    UserId = userId,
                    IsAvailable = request.IsAvailable
                });

            return Ok(response);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new ErrorResponse { Error = "ValidationError", Message = ex.Message });
        }
        catch (PublicPlaceLookupException ex)
        {
            return StatusCode(503, new ErrorResponse { Error = "PlacesUnavailable", Message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting availability");
            return StatusCode(500, new ErrorResponse
            {
                Error = "InternalServerError",
                Message = "Failed to set availability"
            });
        }
    }

    /// <summary>
    /// Players with a live beacon near you. Pass your current position; without
    /// it the search is measured from your own beacon.
    /// </summary>
    [HttpGet("nearby")]
    [ProducesResponseType(typeof(NearbyUsersResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetNearby(
        [FromQuery] int radiusKm = 10,
        [FromQuery] int limit = 50,
        [FromQuery] double? latitude = null,
        [FromQuery] double? longitude = null)
    {
        if (latitude is < -90 or > 90 || longitude is < -180 or > 180)
            return BadRequest(new ErrorResponse { Error = "ValidationError", Message = "Invalid coordinates" });

        radiusKm = Math.Clamp(radiusKm, 1, 50);
        limit = Math.Clamp(limit, 1, 100);

        try
        {
            var userId = GetUserId();
            var response = await _userService.FindNearbyUsersAsync(userId, radiusKm, limit, latitude, longitude);
            return Ok(response);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new ErrorResponse
            {
                Error = "ValidationError",
                Message = ex.Message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error fetching nearby users");
            return StatusCode(500, new ErrorResponse
            {
                Error = "InternalServerError",
                Message = "Failed to fetch nearby users"
            });
        }
    }

    private Guid GetUserId()
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ??
                         User.FindFirst("sub")?.Value;

        if (!Guid.TryParse(userIdClaim, out var userId))
            throw new UnauthorizedAccessException("Invalid user identity");

        return userId;
    }
}
