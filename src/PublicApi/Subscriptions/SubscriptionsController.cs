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

public sealed class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;

    public SubscriptionsController(SubscriptionService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
        => (_billing, _users, _logger) = (billing, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async (user, token) => Ok(await _billing.Plans(token)), ct);

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) =>
        Execute(async (user, token) => Ok(await _billing.Subscribe(user, request.PlanHandle ?? "", token)), ct);

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async (user, token) => Ok(await _billing.MySubscriptions(user, token)), ct);

    private async Task<IActionResult> Execute(Func<ApplicationUser, CancellationToken, Task<IActionResult>> operation, CancellationToken ct)
    {
        var name = User.Identity?.Name;
        var user = name == null ? null : await _users.FindByNameAsync(name);
        if (user == null) return Unauthorized();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await operation(user, deadline.Token); }
        catch (InvalidPlanException) { return BadRequest(new { message = "The selected plan is unavailable." }); }
        catch (BillingRejectedException ex) { return UnprocessableEntity(new { message = ex.Message }); }
        catch (BillingPendingException) { return StatusCode(202, new { message = "The billing request is being reconciled. Check again shortly." }); }
        catch (BillingUnavailableException) { return StatusCode(503, new { message = "Billing is temporarily unavailable." }); }
        catch (SdkException ex)
        {
            _logger.LogWarning("Billing provider request failed: {ErrorType}; status {Status}", ex.GetType().Name, (ex as ApiException)?.StatusCode);
            return StatusCode(503, new { message = "Billing is temporarily unavailable." });
        }
        catch (OperationCanceledException) { return StatusCode(503, new { message = "Billing request timed out." }); }
        catch (Exception ex)
        {
            _logger.LogError("Billing service failure: {ErrorType}", ex.GetType().Name);
            return StatusCode(503, new { message = "Billing is temporarily unavailable." });
        }
    }
}
