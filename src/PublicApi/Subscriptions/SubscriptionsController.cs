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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? ProductHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _log;
    public SubscriptionsController(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> log)
        => (_service, _users, _log) = (service, users, log);

    [HttpGet("api/subscription-plans")]
    public async Task<IActionResult> Plans(CancellationToken ct)
    {
        using var budget = Budget(ct);
        try { return Ok(await _service.Plans(budget.Token)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return TimedOut(); }
        catch (SdkException ex) { return ProviderFailure(ex); }
    }

    [HttpPost("api/subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle)) return BadRequest(new { error = "A productHandle is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        using var budget = Budget(ct);
        try { return Ok(await _service.Subscribe(user, request.ProductHandle, budget.Token)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return TimedOut(); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The selected plan is not available." }); }
        catch (BillingRejectedException) { return UnprocessableEntity(new { error = "The billing provider rejected the enrollment. Check the plan and customer billing settings." }); }
        catch (BillingPendingException) { return Accepted(new { status = "pending", message = "The billing request is being reconciled. Check your subscriptions before trying again." }); }
        catch (SdkException ex) { return ProviderFailure(ex); }
    }

    [HttpGet("api/my-subscriptions")]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        using var budget = Budget(ct);
        try { return Ok(await _service.Mine(user, budget.Token)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return TimedOut(); }
        catch (SdkException ex) { return ProviderFailure(ex); }
    }

    private Task<ApplicationUser?> CurrentUser() => User.Identity?.Name is string name
        ? _users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        return budget;
    }

    private IActionResult TimedOut() => StatusCode(504, new { error = "Billing timed out. An enrollment may still be pending; check your subscriptions." });

    private IActionResult ProviderFailure(SdkException ex)
    {
        _log.LogWarning("Billing provider request failed: {ErrorType}; trace {TraceId}", ex.GetType().Name, HttpContext.TraceIdentifier);
        return StatusCode(502, new { error = "Billing is temporarily unavailable.", traceId = HttpContext.TraceIdentifier });
    }
}
