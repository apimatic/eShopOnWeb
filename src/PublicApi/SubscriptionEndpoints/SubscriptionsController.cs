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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string ProductHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionsController(SubscriptionService subscriptions, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger) : ControllerBase
{
    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async token => Ok(await subscriptions.Plans(token)), ct);

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async token =>
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle)) return BadRequest(new { error = "A product handle is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await subscriptions.Subscribe(user, request.ProductHandle, token));
    }, ct);

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await subscriptions.Mine(user, token));
    }, ct);

    private Task<ApplicationUser?> CurrentUser() => users.FindByNameAsync(User.Identity?.Name ?? "");

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try { return await action(budget.Token); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The selected plan is not available." }); }
        catch (BillingCatalogIncompleteException) { return StatusCode(503, new { error = "The plan catalog is incomplete; please try again later." }); }
        catch (BillingPendingException) { return Conflict(new { error = "The billing request is being reconciled. Check your subscriptions before trying again." }); }
        catch (ApiException ex)
        {
            logger.LogWarning("Billing provider returned status {Status} for {Method}", (int)ex.StatusCode, ex.Method);
            return StatusCode((int)HttpStatusCode.BadGateway, new { error = "The billing provider could not complete the request." });
        }
        catch (SdkException ex)
        {
            logger.LogWarning("Billing provider request failed: {ErrorType}", ex.GetType().Name);
            return StatusCode((int)HttpStatusCode.ServiceUnavailable, new { error = "The billing provider is temporarily unavailable." });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return StatusCode((int)HttpStatusCode.GatewayTimeout, new { error = "The billing request timed out." });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Billing request failed: {ErrorType}", ex.GetType().Name);
            return StatusCode((int)HttpStatusCode.InternalServerError, new { error = "The billing request could not be completed." });
        }
    }
}
