using System;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[Route("api")]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly MaxioService _maxio;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;
    public SubscriptionsController(MaxioService maxio, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
    { _maxio = maxio; _users = users; _logger = logger; }

    private async Task<ApplicationUser?> CurrentUserAsync() => User.FindFirstValue(ClaimTypes.NameIdentifier) is string id ? await _users.FindByIdAsync(id) : null;

    private async Task<IActionResult> RunAsync(Func<ApplicationUser, Task<IActionResult>> action)
    {
        try
        {
            var user = await CurrentUserAsync();
            if (user == null) return Unauthorized();
            return await action(user);
        }
        catch (PlanNotFound) { return NotFound(new { message = "Subscription plan not found." }); }
        catch (SubscriptionNotActive ex) { return Conflict(new { message = "An existing subscription cannot be enrolled again through this API.", state = ex.State }); }
        catch (MaxioValidationFailure) { return UnprocessableEntity(new { message = "The billing service could not accept this enrollment." }); }
        catch (MaxioFailure ex) { _logger.LogWarning("Subscription billing request failed: {Reason}", ex.Message); return StatusCode(503, new { message = ex.Message }); }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogError("Subscription billing request failed ({ErrorType})", ex.GetType().Name); return StatusCode(502, new { message = "The billing service is unavailable." }); }
    }

    [HttpGet("subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => RunAsync(async _ => Ok(await _maxio.GetPlansAsync(ct)));

    [HttpPost("subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct)
        => RunAsync(async user => Ok(await _maxio.SubscribeAsync(user, request, ct)));

    [HttpGet("my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => RunAsync(async user => Ok(await _maxio.MySubscriptionsAsync(user, ct)));
}
