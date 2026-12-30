using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string ProductHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionBillingService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;

    public SubscriptionsController(SubscriptionBillingService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
        => (_billing, _users, _logger) = (billing, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async token => Ok(await _billing.Plans(token)), ct);

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async token =>
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255) return BadRequest();
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _billing.Subscribe(user, request.ProductHandle, token));
    }, ct);

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> MySubscriptions(CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _billing.MySubscriptions(user, token));
    }, ct);

    private Task<ApplicationUser?> CurrentUser() => _users.FindByNameAsync(User.Identity?.Name ?? string.Empty);

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try { return await action(deadline.Token); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The requested plan is not available." }); }
        catch (BillingPendingException) { return Conflict(new { error = "Enrollment is being reconciled. Please check your subscriptions." }); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(504, new { error = "Billing request timed out." }); }
        catch (SdkException ex)
        {
            if (ex is ApiException api)
                _logger.LogWarning("Billing provider request failed: {ErrorType}, HTTP {StatusCode}", ex.GetType().Name, (int)api.StatusCode);
            else _logger.LogWarning("Billing provider request failed: {ErrorType}", ex.GetType().Name);
            return StatusCode(502, new { error = "Billing service is temporarily unavailable." });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError("Billing request failed: {ErrorType}", ex.GetType().Name);
            return StatusCode(503, new { error = "Billing service is temporarily unavailable." });
        }
    }
}
