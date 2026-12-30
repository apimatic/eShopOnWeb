using System;
using System.Threading.Tasks;
using System.Security.Claims;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? PlanHandle);

[ApiController]
[Authorize]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;

    public SubscriptionsController(SubscriptionService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
        => (_billing, _users, _logger) = (billing, users, logger);

    [HttpGet("api/subscription-plans")]
    public async Task<IActionResult> Plans() => await Execute(async () => Ok(await _billing.Plans()));

    [HttpGet("api/my-subscriptions")]
    public async Task<IActionResult> Mine() => await Execute(async () =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _billing.Mine(user));
    });

    [HttpPost("api/subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request) => await Execute(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 160)
            return BadRequest(new { error = "A plan handle is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return BadRequest(new { error = "Your account needs an email address." });
        var result = await _billing.Subscribe(user, request.PlanHandle);
        return result == null ? Accepted(new { status = "pending", message = "The billing outcome is being reconciled." }) : Ok(result);
    });

    private Task<ApplicationUser?> CurrentUser() => _users.FindByIdAsync(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "");

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (ArgumentException) { return BadRequest(new { error = "The selected plan is not available." }); }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio returned HTTP {Status} for a billing operation.", (int)ex.StatusCode);
            return StatusCode(502, new { error = "The billing service could not complete the request." });
        }
        catch (SdkException)
        {
            _logger.LogWarning("Maxio billing operation failed.");
            return StatusCode(502, new { error = "The billing service is temporarily unavailable." });
        }
        catch (OperationCanceledException)
        {
            return StatusCode(504, new { error = "The billing service timed out." });
        }
        catch (InvalidOperationException)
        {
            return StatusCode(503, new { error = "The billing service cannot complete this request." });
        }
        catch (Exception ex)
        {
            _logger.LogError("Billing request failed with {ErrorType}.", ex.GetType().Name);
            return StatusCode(500, new { error = "The billing request could not be completed." });
        }
    }
}
