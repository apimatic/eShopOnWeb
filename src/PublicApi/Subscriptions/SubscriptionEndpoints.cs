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

public record SubscribeRequest(string? PlanHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionEndpoints(BillingService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger) : ControllerBase
{
    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async token => Ok(await billing.GetPlans(token)), ct);

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async token =>
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 160) return BadRequest(new { error = "A valid planHandle is required." });
        var user = await CurrentUser();
        if (user is null) return Unauthorized();
        try
        {
            var result = await billing.Subscribe(user, request.PlanHandle, token);
            return result.Pending ? Accepted(new { status = "pending" }) : Ok(result.Subscription);
        }
        catch (ArgumentException) { return BadRequest(new { error = "The requested plan is not offered." }); }
    }, ct);

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        return user is null ? Unauthorized() : Ok(await billing.MySubscriptions(user.Id, token));
    }, ct);

    private Task<ApplicationUser?> CurrentUser() => users.FindByNameAsync(User.Identity?.Name ?? "");

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await action(budget.Token); }
        catch (ApiException e) when (e.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            logger.LogWarning("Billing provider rejected a request. Trace: {TraceId}", HttpContext.TraceIdentifier);
            return UnprocessableEntity(new { error = "The billing provider rejected the request.", traceId = HttpContext.TraceIdentifier });
        }
        catch (Exception e) when (e is SdkException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogWarning("Billing request failed ({Type}). Trace: {TraceId}", e.GetType().Name, HttpContext.TraceIdentifier);
            return StatusCode(503, new { error = "Billing is temporarily unavailable.", traceId = HttpContext.TraceIdentifier });
        }
    }
}
