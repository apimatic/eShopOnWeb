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

public record SubscribeRequest(string ProductHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionsController(SubscriptionService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger) : ControllerBase
{
    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans() => Execute(async ct => Ok(await billing.Plans(ct)));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request) => Execute(async ct =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await billing.Subscribe(user, request.ProductHandle, ct));
    });

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine() => Execute(async ct =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await billing.Mine(user, ct));
    });

    private Task<ApplicationUser?> CurrentUser() => users.FindByIdAsync(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "");

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await action(deadline.Token); }
        catch (InvalidPlanException) { return BadRequest(new { error = "Choose an available plan." }); }
        catch (BillingRejectedException) { return UnprocessableEntity(new { error = "The billing provider rejected the request." }); }
        catch (BillingPendingException) { return Conflict(new { error = "The billing request is being reconciled. Please check your subscriptions later." }); }
        catch (SdkException ex)
        {
            logger.LogWarning("Billing provider request failed: {Category}; status {Status}", ex.GetType().Name, (ex as ApiException)?.StatusCode);
            return StatusCode(502, new { error = "Billing is temporarily unavailable." });
        }
        catch (OperationCanceledException) { return StatusCode(504, new { error = "Billing request timed out." }); }
        catch (Exception ex)
        {
            logger.LogError("Subscription request failed: {Category}", ex.GetType().Name);
            return StatusCode(500, new { error = "The subscription request could not be completed." });
        }
    }
}
