using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[ApiController]
[Controller]
[Authorize]
public class SubscriptionEndpoints : ControllerBase
{
    private readonly SubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpoints> _logger;

    public SubscriptionEndpoints(SubscriptionService subscriptions, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger)
        => (_subscriptions, _users, _logger) = (subscriptions, users, logger);

    private Task<ApplicationUser?> CurrentUser() => _users.GetUserAsync(User);

    [HttpGet("api/subscription-plans")]
    public async Task<IActionResult> Plans(CancellationToken ct) => await Safe(async () =>
        Ok(new PlanListResponse(await _subscriptions.Plans(ct))));

    [HttpGet("api/my-subscriptions")]
    public async Task<IActionResult> Mine(CancellationToken ct) => await Safe(async () =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _subscriptions.Mine(user, ct));
    });

    [HttpPost("api/subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => await Safe(async () =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 255)
            return BadRequest(new { error = "A valid planHandle is required." });
        var result = await _subscriptions.Subscribe(user, request.PlanHandle, ct);
        if (result.Pending) return Accepted(new { status = "pending", message = "The enrollment outcome is being reconciled. Retry this request later." });
        return Ok(result.Subscription);
    });

    private async Task<IActionResult> Safe(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (PlanNotFoundException) { return NotFound(new { error = "Plan not found." }); }
        catch (InvalidCustomerException) { return BadRequest(new { error = "Your account must have an email address." }); }
        catch (EnrollmentReviewException) { return Conflict(new { error = "The previous enrollment needs review before it can be retried." }); }
        catch (MaxioException ex)
        {
            _logger.LogWarning("Maxio request failed with status {Status}.", ex.Status);
            if (ex.Status == HttpStatusCode.TooManyRequests)
            {
                Response.Headers.RetryAfter = "120";
                return StatusCode(503, new { error = "The billing service is busy. Retry after two minutes." });
            }
            if (ex.Status == HttpStatusCode.UnprocessableEntity)
                return UnprocessableEntity(new { error = "The billing service rejected the enrollment or requires further action. Contact support before retrying." });
            return StatusCode(502, new { error = "The billing service is unavailable or the enrollment outcome is pending." });
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Maxio transport failed: {ExceptionType}.", ex.GetType().Name);
            return StatusCode(502, new { error = "The billing service is unavailable or the enrollment outcome is pending." });
        }
        catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            return StatusCode(504, new { error = "The billing service timed out; the enrollment outcome may be pending." });
        }
    }
}
