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
public class SubscriptionEndpoints : ControllerBase
{
    private readonly SubscriptionBillingService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpoints> _logger;

    public SubscriptionEndpoints(SubscriptionBillingService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger)
    { _billing = billing; _users = users; _logger = logger; }

    private Task<ApplicationUser?> CurrentUser()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return userId == null ? _users.FindByNameAsync(User.FindFirstValue(ClaimTypes.Name) ?? "") : _users.FindByIdAsync(userId);
    }

    [HttpGet("api/subscription-plans")]
    public async Task<IActionResult> Plans(CancellationToken ct)
    {
        if (await CurrentUser() == null) return Unauthorized();
        try { return Ok(await _billing.ListPlans(ct)); }
        catch (SdkException ex) { return ProviderFailure(ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(504); }
    }

    [HttpPost("api/subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct)
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        try { return Ok(await _billing.Subscribe(user, request.ProductHandle, ct)); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The requested plan is unavailable or the account has no email address." }); }
        catch (BillingPendingException) { return Conflict(new { error = "The billing request is still being reconciled. No duplicate request was sent." }); }
        catch (SdkException ex) { return ProviderFailure(ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(504); }
    }

    [HttpGet("api/my-subscriptions")]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        try { return Ok(await _billing.ListMine(user, ct)); }
        catch (SdkException ex) { return ProviderFailure(ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(504); }
    }

    private IActionResult ProviderFailure(SdkException ex)
    {
        _logger.LogWarning("Billing provider request failed; status {Status}, category {Category}", (ex as ApiException)?.StatusCode, ex.GetType().FullName);
        return StatusCode(502, new { error = "The billing provider could not complete the request." });
    }
}
