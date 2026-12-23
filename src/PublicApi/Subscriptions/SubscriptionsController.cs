using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string ProductHandle);

[ApiController]
[Authorize]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;
    public SubscriptionsController(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger) => (_service, _users, _logger) = (service, users, logger);

    private async Task<ApplicationUser?> CurrentUser() => User.Identity?.Name is { } name ? await _users.FindByNameAsync(name) : null;

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async () => Ok(await _service.Plans(ct)));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async () =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _service.Subscribe(user, request.ProductHandle, ct));
    });

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async () =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _service.Mine(user, ct));
    });

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (InvalidPlanException) { return BadRequest(new { message = "Select an available subscription plan." }); }
        catch (BillingConflictException) { return Conflict(new { message = "This request is being processed or its outcome is being reconciled." }); }
        catch (CatalogLimitException) { return StatusCode(503, new { message = "Subscription catalog is temporarily unavailable." }); }
        catch (ApiException ex) { _logger.LogWarning("Billing provider returned HTTP {StatusCode}.", (int)ex.StatusCode); return StatusCode(502, new { message = "Billing is temporarily unavailable; the request may still be processing." }); }
        catch (SdkException ex) { _logger.LogWarning("Billing provider request failed ({FailureType}).", ex.GetType().Name); return StatusCode(502, new { message = "Billing is temporarily unavailable; the request may still be processing." }); }
    }
}
