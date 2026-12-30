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

public record SubscribeRequest(string? PlanHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[Route("api")]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionBillingService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;

    public SubscriptionsController(SubscriptionBillingService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
        => (_billing, _users, _logger) = (billing, users, logger);

    [HttpGet("subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async token => Ok(await _billing.GetPlans(token)), ct);

    [HttpPost("subscriptions")]
    public Task<IActionResult> Subscribe(SubscribeRequest request, CancellationToken ct) => Execute(async token =>
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) return BadRequest(new { error = "A planHandle is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _billing.Subscribe(user, request.PlanHandle, token));
    }, ct);

    [HttpGet("my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _billing.MySubscriptions(user, token));
    }, ct);

    private Task<ApplicationUser?> CurrentUser() => _users.GetUserAsync(User);

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try { return await action(budget.Token); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The selected plan is not offered." }); }
        catch (MissingCustomerEmailException) { return BadRequest(new { error = "An account email is required to subscribe." }); }
        catch (BillingPendingException) { return StatusCode(409, new { error = "The request is being reconciled. Check your subscriptions before trying again." }); }
        catch (ApiException ex)
        {
            _logger.LogWarning("Billing provider returned status {StatusCode}.", (int)ex.StatusCode);
            return StatusCode(503, new { error = "Billing is temporarily unavailable." });
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            _logger.LogWarning("Billing provider request failed ({ExceptionType}).", ex.GetType().Name);
            return StatusCode(503, new { error = "Billing is temporarily unavailable." });
        }
        catch (Exception ex)
        {
            _logger.LogError("Subscription request failed ({ExceptionType}).", ex.GetType().Name);
            return StatusCode(500, new { error = "The subscription request could not be completed." });
        }
    }
}
