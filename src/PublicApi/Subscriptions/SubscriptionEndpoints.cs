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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string ProductHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionController : ControllerBase
{
    private readonly SubscriptionBillingService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionController> _log;

    public SubscriptionController(SubscriptionBillingService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionController> log)
        => (_billing, _users, _log) = (billing, users, log);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken cancellationToken) => Execute(async ct => Ok(await _billing.Plans(ct)), cancellationToken);

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken cancellationToken) => Execute(async ct =>
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle)) return BadRequest(new { message = "A product handle is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _billing.Subscribe(user, request.ProductHandle, ct));
    }, cancellationToken);

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken cancellationToken) => Execute(async ct =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _billing.Mine(user, ct));
    }, cancellationToken);

    private Task<ApplicationUser?> CurrentUser() => _users.FindByNameAsync(User.Identity?.Name ?? "");

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken requestCancellation)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await action(budget.Token); }
        catch (PlanNotOfferedException) { return BadRequest(new { message = "The selected plan is not offered." }); }
        catch (BillingPendingException) { return StatusCode(202, new { message = "The billing request is pending reconciliation." }); }
        catch (ApiException ex)
        {
            _log.LogWarning("Billing provider returned status {StatusCode}; trace {TraceId}.", (int)ex.StatusCode, HttpContext.TraceIdentifier);
            return StatusCode(502, new { message = "The billing provider could not complete the request." });
        }
        catch (SdkException)
        {
            _log.LogWarning("Billing provider request failed; trace {TraceId}.", HttpContext.TraceIdentifier);
            return StatusCode(502, new { message = "The billing provider is unavailable." });
        }
        catch (OperationCanceledException) when (!requestCancellation.IsCancellationRequested)
        {
            return StatusCode(504, new { message = "The billing request timed out." });
        }
    }
}
