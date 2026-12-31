using System;
using System.Threading;
using System.Security.Claims;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[ApiController]
[Authorize(AuthenticationSchemes = "Bearer")]
public class SubscriptionEndpoints : ControllerBase
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpoints> _logger;
    public SubscriptionEndpoints(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger) => (_service, _users, _logger) = (service, users, logger);

    private async Task<IActionResult> Run(Func<ApplicationUser, Task<IActionResult>> action)
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = id == null ? null : await _users.FindByIdAsync(id);
        if (user == null) return Unauthorized();
        try { return await action(user); }
        catch (InvalidPlanException) { return BadRequest(new { error = "Choose an available subscription plan and ensure your account has an email address." }); }
        catch (BillingConflictException ex) { return Conflict(new { error = ex.Message }); }
        catch (SdkException ex)
        {
            _logger.LogWarning("Billing provider call failed: {ErrorType}, status {Status}", ex.GetType().Name, (ex as ApiException)?.StatusCode);
            return StatusCode(502, new { error = "Billing service is temporarily unavailable." });
        }
        catch (OperationCanceledException) { return StatusCode(503, new { error = "Billing service timed out." }); }
    }

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Run(async _ => Ok(await _service.Plans(ct)));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Run(async u => Ok(await _service.Subscribe(u, request.PlanHandle, ct)));

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Run(async u => Ok(await _service.Mine(u, ct)));
}

