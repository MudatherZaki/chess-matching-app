using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ChessApp.Backend.Data;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Models;
using ChessApp.Backend.Services;

namespace ChessApp.Backend.Controllers;

/// <summary>
/// Phones that get push notifications. The app registers its Firebase token
/// after sign-in (and whenever it changes) and removes it on sign-out.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
public class DevicesController : ControllerBase
{
    // Old phones fall off once someone has more than this many
    private const int MaxDevicesPerUser = 10;

    private readonly ApplicationDbContext _dbContext;

    public DevicesController(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    /// <summary>Register this phone for push notifications</summary>
    [HttpPut]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Register([FromBody] RegisterDeviceRequest request)
    {
        var userId = GetUserId();
        var now = DateTime.UtcNow;
        var language = PushTexts.NormalizeLanguage(request.Language);

        // Signing in as someone else on the same phone moves the token to them
        var device = await _dbContext.DeviceTokens.FirstOrDefaultAsync(d => d.Token == request.Token);
        if (device == null)
        {
            device = new DeviceToken { Id = Guid.NewGuid(), Token = request.Token, CreatedAt = now };
            _dbContext.DeviceTokens.Add(device);
        }
        device.UserId = userId;
        device.Platform = request.Platform;
        device.Language = language;
        device.LastSeenAt = now;
        await _dbContext.SaveChangesAsync();

        var stale = await _dbContext.DeviceTokens
            .Where(d => d.UserId == userId)
            .OrderByDescending(d => d.LastSeenAt)
            .Skip(MaxDevicesPerUser)
            .Select(d => d.Id)
            .ToListAsync();
        if (stale.Count > 0)
            await _dbContext.DeviceTokens.Where(d => stale.Contains(d.Id)).ExecuteDeleteAsync();

        return NoContent();
    }

    /// <summary>Stop push notifications to this phone (on sign-out)</summary>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Unregister([FromQuery] string token)
    {
        var userId = GetUserId();
        await _dbContext.DeviceTokens
            .Where(d => d.Token == token && d.UserId == userId)
            .ExecuteDeleteAsync();
        return NoContent();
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
