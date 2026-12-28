using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Services;

namespace ChessApp.Backend.Controllers;

/// <summary>
/// Chess tournaments to go to: FIDE-rated ones imported daily from FIDE, and
/// friendly ones added by people an admin allowed to.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize(Policy = EmailVerifiedRequirement.PolicyName)]
public class TournamentsController : ControllerBase
{
    private readonly ITournamentService _tournaments;
    private readonly ILogger<TournamentsController> _logger;

    public TournamentsController(ITournamentService tournaments, ILogger<TournamentsController> logger)
    {
        _tournaments = tournaments;
        _logger = logger;
    }

    /// <summary>
    /// Upcoming and ongoing tournaments near a point, soonest first.
    /// source: "fide", "friendly" or empty for both.
    /// </summary>
    [HttpGet("nearby")]
    [ProducesResponseType(typeof(TournamentsResponse), StatusCodes.Status200OK)]
    public Task<IActionResult> GetNearby(
        [FromQuery] double latitude,
        [FromQuery] double longitude,
        [FromQuery] int radiusKm = 100,
        [FromQuery] string? source = null,
        [FromQuery] int limit = 100)
    {
        if (latitude is < -90 or > 90 || longitude is < -180 or > 180)
            return Task.FromResult<IActionResult>(BadRequest(new ErrorResponse
            {
                Error = "ValidationError",
                Message = "Invalid coordinates"
            }));

        radiusKm = Math.Clamp(radiusKm, 1, SearchRules.MaxRadiusKm);
        limit = Math.Clamp(limit, 1, 200);

        return Run("fetch nearby tournaments", async userId =>
            Ok(await _tournaments.GetNearbyAsync(userId, latitude, longitude, radiusKm, source, limit)));
    }

    /// <summary>Whether you may add tournaments, and whether you're an admin.</summary>
    [HttpGet("permissions")]
    [ProducesResponseType(typeof(TournamentPermissionsResponse), StatusCodes.Status200OK)]
    public Task<IActionResult> GetPermissions() =>
        Run("fetch tournament permissions", async userId => Ok(await _tournaments.GetPermissionsAsync(userId)));

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(TournamentDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Get(Guid id) =>
        Run("fetch tournament", async userId => Ok(await _tournaments.GetAsync(userId, id)));

    /// <summary>Add a friendly tournament (needs permission from an admin).</summary>
    [HttpPost]
    [ProducesResponseType(typeof(TournamentDto), StatusCodes.Status201Created)]
    public Task<IActionResult> Create([FromBody] SaveTournamentRequest request) =>
        Run("add tournament", async userId => StatusCode(201, await _tournaments.CreateAsync(userId, request)));

    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(TournamentDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Update(Guid id, [FromBody] SaveTournamentRequest request) =>
        Run("update tournament", async userId => Ok(await _tournaments.UpdateAsync(userId, id, request)));

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public Task<IActionResult> Delete(Guid id) =>
        Run("delete tournament", async userId =>
        {
            await _tournaments.DeleteAsync(userId, id);
            return NoContent();
        });

    /// <summary>Set the exact venue of a FIDE tournament (needs permission to add tournaments).</summary>
    [HttpPut("{id:guid}/venue")]
    [ProducesResponseType(typeof(TournamentDto), StatusCodes.Status200OK)]
    public Task<IActionResult> SetVenue(Guid id, [FromBody] SetTournamentVenueRequest request) =>
        Run("set tournament venue", async userId => Ok(await _tournaments.SetVenueAsync(userId, id, request)));

    /// <summary>Admins: find users by name or email; without a search, everyone who can add tournaments.</summary>
    [HttpGet("organizers")]
    [ProducesResponseType(typeof(OrganizersResponse), StatusCodes.Status200OK)]
    public Task<IActionResult> GetOrganizers([FromQuery] string? search = null) =>
        Run("fetch organizers", async userId => Ok(await _tournaments.SearchUsersAsync(userId, search)));

    /// <summary>Admins: let a user add tournaments, or stop them.</summary>
    [HttpPut("organizers/{userId:guid}")]
    [ProducesResponseType(typeof(OrganizerDto), StatusCodes.Status200OK)]
    public Task<IActionResult> SetOrganizer(Guid userId, [FromBody] SetTournamentPermissionRequest request) =>
        Run("update organizer", async adminId =>
            Ok(await _tournaments.SetPermissionAsync(adminId, userId, request.CanAddTournaments)));

    private async Task<IActionResult> Run(string action, Func<Guid, Task<IActionResult>> body)
    {
        try
        {
            return await body(GetUserId());
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new ErrorResponse { Error = "NotFound", Message = ex.Message });
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(403, new ErrorResponse { Error = "Forbidden", Message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new ErrorResponse { Error = "ValidationError", Message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to {Action}", action);
            return StatusCode(500, new ErrorResponse { Error = "InternalServerError", Message = $"Failed to {action}" });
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
