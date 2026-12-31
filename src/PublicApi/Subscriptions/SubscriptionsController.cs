using System;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string? PlanHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionBillingService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;

    public SubscriptionsController(SubscriptionBillingService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
        => (_billing, _users, _logger) = (billing, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken token) => Run(async () => Ok(await _billing.Plans(token)));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken token) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) return BadRequest(new { error = "planHandle is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _billing.Subscribe(user, request.PlanHandle, token));
    });

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken token) => Run(async () =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _billing.Mine(user, token));
    });

    private Task<ApplicationUser?> CurrentUser() => _users.FindByIdAsync(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "");

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The selected plan is not available." }); }
        catch (BillingPendingException) { return StatusCode(409, new { error = "The billing operation is pending reconciliation." }); }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity && ex.Error.TryGetErrorListResponseModel(out _))
        {
            ex.Error.TryGetErrorListResponseModel(out var detail);
            return UnprocessableEntity(new { errors = detail!.Errors });
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio request failed with status {StatusCode}; trace {TraceId}", (int)ex.StatusCode, HttpContext.TraceIdentifier);
            return StatusCode(ex.StatusCode == HttpStatusCode.UnprocessableEntity ? 422 : 502, new { error = "The billing provider could not complete the request." });
        }
        catch (SdkException)
        {
            _logger.LogWarning("Maxio request failed; trace {TraceId}", HttpContext.TraceIdentifier);
            return StatusCode(502, new { error = "The billing provider is unavailable." });
        }
        catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            return StatusCode(504, new { error = "The billing provider timed out." });
        }
    }
}
