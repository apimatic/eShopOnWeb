using System;
using System.Net;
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

public record SubscribeRequest(string ProductHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionBilling _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;
    public SubscriptionsController(SubscriptionBilling billing, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
        => (_billing, _users, _logger) = (billing, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async () => Ok(await _billing.Plans(ct)));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 150) return BadRequest("A valid productHandle is required.");
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _billing.Subscribe(user, request.ProductHandle, ct));
    });

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async () =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _billing.Mine(user, ct));
    });

    private Task<ApplicationUser?> CurrentUser() => _users.FindByNameAsync(User.Identity?.Name ?? "");

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (InvalidPlanException) { return BadRequest("Plan is unavailable or the plan list is incomplete."); }
        catch (BillingProfileException) { return BadRequest("An email address is required for billing."); }
        catch (BillingPendingException) { return Conflict("The billing operation is pending reconciliation. Check your subscriptions before trying again."); }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio returned HTTP {Status}", (int)ex.StatusCode);
            return StatusCode((int)HttpStatusCode.BadGateway, "The billing provider could not complete the request.");
        }
        catch (SdkException ex)
        {
            _logger.LogWarning("Maxio request failed: {ErrorType}", ex.GetType().Name);
            return StatusCode((int)HttpStatusCode.BadGateway, "The billing provider could not complete the request.");
        }
    }
}
