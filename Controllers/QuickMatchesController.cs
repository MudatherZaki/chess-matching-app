using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Services;

namespace ChessApp.Backend.Controllers;

/// <summary>
/// Quick matches: ask a player whose beacon is live to play right now
/// </summary>
[ApiController]
[Route("api/v1/quick-matches")]
[Authorize(Policy = EmailVerifiedRequirement.PolicyName)]
public class QuickMatchesController : ControllerBase
{
    private readonly IQuickMatchService _quickMatches;
    private readonly ILogger<QuickMatchesController> _logger;

    public QuickMatchesController(IQuickMatchService quickMatches, ILogger<QuickMatchesController> logger)
    {
        _quickMatches = quickMatches;
        _logger = logger;
    }

    [HttpPost]
    [ProducesResponseType(typeof(QuickMatchDto), StatusCodes.Status201Created)]
    public Task<IActionResult> Send([FromBody] SendQuickMatchRequest request) =>
        Run("send quick match", async userId => StatusCode(201, await _quickMatches.SendAsync(userId, request)));

    /// <summary>Pending quick matches sent to you, and the one you sent</summary>
    [HttpGet("mine")]
    [ProducesResponseType(typeof(QuickMatchesResponse), StatusCodes.Status200OK)]
    public Task<IActionResult> GetMine() =>
        Run("fetch quick matches", async userId => Ok(await _quickMatches.GetMineAsync(userId)));

    /// <summary>Accept: starts a gathering at your beacon's place with the two of you</summary>
    [HttpPost("{id}/accept")]
    [ProducesResponseType(typeof(QuickMatchDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Accept(Guid id, [FromBody] AcceptQuickMatchRequest request) =>
        Run("accept quick match", async userId => Ok(await _quickMatches.AcceptAsync(id, userId, request)));

    [HttpPost("{id}/decline")]
    [ProducesResponseType(typeof(QuickMatchDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Decline(Guid id) =>
        Run("decline quick match", async userId => Ok(await _quickMatches.DeclineAsync(id, userId)));

    [HttpPost("{id}/cancel")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public Task<IActionResult> Cancel(Guid id) =>
        Run("cancel quick match", async userId =>
        {
            await _quickMatches.CancelAsync(id, userId);
            return NoContent();
        });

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
