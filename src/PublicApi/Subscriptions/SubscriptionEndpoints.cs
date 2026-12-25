using System;
using System.Net.Http;
using System.Collections.Generic;
using System.Text.Json;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeRequest
{
    public string? ProductHandle { get; set; }
}

[Controller]
[ApiController]
[Authorize(AuthenticationSchemes = "Bearer")]
public sealed class SubscriptionEndpoints : ControllerBase
{
    private readonly MaxioClient _maxio;
    private readonly SubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpoints> _logger;
    public SubscriptionEndpoints(MaxioClient maxio, SubscriptionService subscriptions, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger)
    { _maxio = maxio; _subscriptions = subscriptions; _users = users; _logger = logger; }

    [HttpGet("api/subscription-plans")]
    public async Task<IActionResult> Plans(CancellationToken ct) => await Execute(async () => Ok(await _maxio.PlansAsync(ct)));

    [HttpPost("api/subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 128)
            return BadRequest(new { error = "A productHandle of at most 128 characters is required." });
        return await Execute(async () =>
        {
            var user = await CurrentUser();
            if (user == null) return Unauthorized();
            if (string.IsNullOrWhiteSpace(user.Email)) return BadRequest(new { error = "Your account needs an email address." });
            return Ok(await _subscriptions.SubscribeAsync(user, request.ProductHandle, ct));
        });
    }

    [HttpGet("api/my-subscriptions")]
    public async Task<IActionResult> Mine(CancellationToken ct) => await Execute(async () =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _subscriptions.MineAsync(user, ct));
    });

    private Task<ApplicationUser?> CurrentUser()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return userId == null ? _users.FindByNameAsync(User.Identity?.Name ?? "") : _users.FindByIdAsync(userId);
    }
    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (UnknownPlanException) { return BadRequest(new { error = "Unknown or unavailable subscription plan." }); }
        catch (EnrollmentPendingException) { return Conflict(new { error = "Enrollment is pending confirmation. Retry later; no new enrollment will be submitted." }); }
        catch (EnrollmentRejectedException) { return UnprocessableEntity(new { error = "Maxio rejected this enrollment. Contact support before trying again." }); }
        catch (Exception ex) when (ex is MaxioException or HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            _logger.LogWarning("Subscription operation failed ({FailureType}).", ex.GetType().Name);
            return StatusCode(502, new { error = "Billing service is unavailable or returned an invalid response. Retry later." });
        }
    }
}


