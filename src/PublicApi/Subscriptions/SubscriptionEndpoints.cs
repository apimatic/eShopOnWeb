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

public sealed record SubscribeRequest(string PlanHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionEndpoints : ControllerBase
{
    private readonly SubscriptionService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpoints> _logger;

    public SubscriptionEndpoints(SubscriptionService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger)
        => (_billing, _users, _logger) = (billing, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async token => Ok(await _billing.Plans(token)), ct);

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 200) return BadRequest(new { error = "A valid plan handle is required." });
        return Ok(await _billing.Subscribe(user, request.PlanHandle, token));
    }, ct);

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _billing.Mine(user, token));
    }, ct);

    private Task<ApplicationUser?> CurrentUser()
    {
        var name = User.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrWhiteSpace(name) ? Task.FromResult<ApplicationUser?>(null) : _users.FindByNameAsync(name);
    }

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken requestAborted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        try { return await action(deadline.Token); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The requested plan is not available." }); }
        catch (BillingConflictException) { return Conflict(new { error = "The billing request is still being resolved. Try again later." }); }
        catch (SdkException ex)
        {
            _logger.LogWarning("Billing provider request failed: {ErrorType}", ex.GetType().Name);
            return StatusCode(502, new { error = "The billing service could not complete the request." });
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return StatusCode(504, new { error = "The billing request timed out." });
        }
    }
}
