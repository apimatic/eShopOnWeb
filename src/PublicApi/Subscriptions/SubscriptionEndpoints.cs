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

public sealed record SubscribeRequest(string ProductHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionEndpoints : ControllerBase
{
    private readonly SubscriptionBillingService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpoints> _logger;

    public SubscriptionEndpoints(SubscriptionBillingService billing, UserManager<ApplicationUser> users,
        ILogger<SubscriptionEndpoints> logger) { _billing = billing; _users = users; _logger = logger; }

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async token => Ok(await _billing.GetPlans(token)), ct);

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _billing.Subscribe(user, request.ProductHandle, token));
    }, ct);

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _billing.GetMine(user, token));
    }, ct);

    private Task<ApplicationUser?> CurrentUser() => _users.FindByNameAsync(User.FindFirstValue(ClaimTypes.Name) ?? "");

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try { return await action(timeout.Token); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        catch (BillingConflictException ex) { return Conflict(new { error = ex.Message }); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return StatusCode(504, new { error = "Billing request timed out." }); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio returned status {Status} ({ErrorType}).", (int)ex.StatusCode, ex.GetType().Name);
            return StatusCode(502, new { error = "Billing service is unavailable." });
        }
        catch (SdkException ex)
        {
            _logger.LogWarning("Maxio request failed ({ErrorType}).", ex.GetType().Name);
            return StatusCode(502, new { error = "Billing service is unavailable." });
        }
        catch (Exception ex)
        {
            _logger.LogError("Billing request failed ({ErrorType}).", ex.GetType().Name);
            return StatusCode(500, new { error = "The billing request could not be completed." });
        }
    }
}
