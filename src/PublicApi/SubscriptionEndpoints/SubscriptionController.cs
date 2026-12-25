using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? PlanHandle);

[ApiController]
[Authorize]
public sealed class SubscriptionController : ControllerBase
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionController> _logger;
    public SubscriptionController(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscriptionController> logger)
        => (_service, _users, _logger) = (service, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken token) => Execute(async () => Ok(await _service.Plans(token)));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken token) => Execute(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 200) return BadRequest(new { error = "A valid planHandle is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _service.Subscribe(user, request.PlanHandle, token));
    });

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken token) => Execute(async () =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _service.Mine(user, token));
    });

    private Task<ApplicationUser?> CurrentUser() => _users.FindByNameAsync(User.Identity?.Name ?? string.Empty);

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (PlanUnavailableException) { return BadRequest(new { error = "The selected plan is unavailable or account email is missing." }); }
        catch (BillingPendingException) { return Conflict(new { error = "The billing request is being reconciled. No duplicate request was sent." }); }
        catch (ApiException e)
        {
            _logger.LogWarning("Billing provider returned HTTP {Status}", (int)e.StatusCode);
            return StatusCode(502, new { error = "The billing provider could not complete the request." });
        }
        catch (SdkException e)
        {
            _logger.LogWarning("Billing provider failure: {Type}", e.GetType().Name);
            return StatusCode(503, new { error = "The billing provider is unavailable." });
        }
        catch (OperationCanceledException) { return StatusCode(503, new { error = "The billing request timed out." }); }
    }
}
