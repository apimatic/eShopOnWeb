using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? PlanHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionEndpoints : ControllerBase
{
    private readonly SubscriptionBillingService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpoints> _logger;

    public SubscriptionEndpoints(SubscriptionBillingService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger)
        => (_billing, _users, _logger) = (billing, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async () => Ok(await _billing.Plans(ct)));

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async () =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _billing.Mine(user, ct));
    });

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) return BadRequest(new { error = "PlanHandle is required." });
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _billing.Subscribe(user, request.PlanHandle, ct));
    });

    private Task<ApplicationUser?> CurrentUser() => _users.FindByNameAsync(User.FindFirstValue(ClaimTypes.Name) ?? "");

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The selected plan is not offered." }); }
        catch (InvalidBillingAccountException) { return BadRequest(new { error = "The account requires an email address." }); }
        catch (IncompleteCatalogException) { return StatusCode(503, new { error = "The plan catalog could not be completely checked." }); }
        catch (BillingPendingException) { return Conflict(new { error = "The subscription request is being reconciled. Try again later." }); }
        catch (ApiException ex)
        {
            _logger.LogWarning("Billing provider returned status {Status} for {Operation}", (int)ex.StatusCode, ex.Method);
            return StatusCode(502, new { error = "The billing provider could not process the request." });
        }
        catch (SdkException ex)
        {
            _logger.LogWarning("Billing provider call failed: {FailureType}", ex.GetType().Name);
            return StatusCode(503, new { error = "The billing provider is unavailable." });
        }
        catch (OperationCanceledException)
        {
            return StatusCode(503, new { error = "The billing request timed out." });
        }
    }
}
