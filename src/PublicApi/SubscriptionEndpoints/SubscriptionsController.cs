using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string? PlanHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[Route("api")]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;
    public SubscriptionsController(SubscriptionService subscriptions, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
        => (_subscriptions, _users, _logger) = (subscriptions, users, logger);

    [HttpGet("subscription-plans")]
    public async Task<IActionResult> Plans(CancellationToken ct) => await Run(async () => Ok(await _subscriptions.ListPlans(ct)));

    [HttpPost("subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => await Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) return BadRequest(new { error = "planHandle is required" });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        var result = await _subscriptions.Subscribe(user, request.PlanHandle, ct);
        if (result.InvalidPlan) return BadRequest(new { error = "Plan is not available." });
        return result.Subscription == null ? Accepted(new { status = "pending", message = "Subscription is being reconciled. Check your account again shortly." }) : Ok(result.Subscription);
    });

    [HttpGet("my-subscriptions")]
    public async Task<IActionResult> Mine(CancellationToken ct) => await Run(async () =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(new { subscriptions = await _subscriptions.Mine(user, ct) });
    });

    private Task<ApplicationUser?> CurrentUser() => _users.FindByNameAsync(User.Identity?.Name ?? "");

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (SdkException ex)
        {
            var status = (ex as ApiException)?.StatusCode;
            _logger.LogWarning("Maxio call failed: {ErrorType}, status {Status}", ex.GetType().Name, status);
            return StatusCode(502, new { error = "The billing service is temporarily unavailable." });
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError("Subscription request failed: {ErrorType}", ex.GetType().Name);
            return StatusCode(500, new { error = "The subscription request could not be completed." });
        }
    }
}
