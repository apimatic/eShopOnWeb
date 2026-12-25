using System;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Claims;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string? PlanHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;
    public SubscriptionsController(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
        => (_service, _users, _logger) = (service, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Boundary(async () => Ok(await _service.Plans(ct)));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe(SubscribeRequest request) => Boundary(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) return BadRequest("A plan handle is required.");
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return BadRequest("Your account needs an email address.");
        try
        {
            var result = await _service.Subscribe(user, request.PlanHandle);
            return result.Status switch
            {
                "complete" => Ok(result),
                "different_plan" => Conflict(result),
                _ => Accepted(result)
            };
        }
        catch (ArgumentException) { return BadRequest("The selected plan is not available."); }
    });

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine() => Boundary(async () =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _service.Mine(user.Id));
    });

    private Task<ApplicationUser?> CurrentUser() => _users.FindByIdAsync(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "");

    private async Task<IActionResult> Boundary(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (SdkException ex)
        {
            if (ex is ApiException api)
                _logger.LogWarning("Maxio request failed with HTTP {Status}", (int)api.StatusCode);
            else
                _logger.LogWarning("Maxio request failed: {ErrorType}", ex.GetType().Name);
            return StatusCode(502, "Billing is temporarily unavailable.");
        }
    }
}
