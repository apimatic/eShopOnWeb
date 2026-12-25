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

public sealed record SubscribeRequest(string? ProductHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly BillingService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;
    public SubscriptionsController(BillingService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
        => (_billing, _users, _logger) = (billing, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async token => Ok(await _billing.Plans(token)), ct);

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async token =>
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 200)
            return BadRequest(new { error = "A valid productHandle is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _billing.Subscribe(user, request.ProductHandle, token));
    }, ct);

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _billing.Mine(user, token));
    }, ct);

    private Task<ApplicationUser?> CurrentUser() => _users.FindByNameAsync(User.Identity?.Name ?? "");

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken requestAborted)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await action(budget.Token); }
        catch (BillingPendingException) { return Accepted(new { status = "pending", message = "Billing is being reconciled. Check your subscriptions shortly." }); }
        catch (BillingRejectedException) { return UnprocessableEntity(new { error = "The billing provider rejected the request." }); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidOperationException)
        {
            _logger.LogWarning("Billing request failed ({ErrorType}).", ex.GetType().Name);
            return StatusCode(503, new { error = "Billing is temporarily unavailable." });
        }
        catch (Exception ex)
        {
            _logger.LogError("Billing request failed ({ErrorType}).", ex.GetType().Name);
            return StatusCode(500, new { error = "The billing request could not be completed." });
        }
    }
}
