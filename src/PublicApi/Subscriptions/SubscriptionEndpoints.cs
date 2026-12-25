using System;
using System.Diagnostics;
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

[ApiController]
[Route("api")]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionEndpoints(SubscriptionService subscriptions, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger) : ControllerBase
{
    [HttpGet("subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken cancellationToken) => Execute(async ct => Ok(await subscriptions.PlansAsync(ct)), cancellationToken);

    [HttpPost("subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken cancellationToken) => Execute(async ct =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        var result = await subscriptions.SubscribeAsync(user, request, ct);
        return result.Pending ? Accepted(result) : Ok(result);
    }, cancellationToken);

    [HttpGet("my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken cancellationToken) => Execute(async ct =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await subscriptions.MineAsync(user, ct));
    }, cancellationToken);

    private async Task<ApplicationUser?> CurrentUser()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return null;
        return await users.FindByIdAsync(userId);
    }

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> operation, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var started = Stopwatch.GetTimestamp();
        try { return await operation(budget.Token); }
        catch (ArgumentException) { return BadRequest(new { error = "Invalid subscription request or unavailable plan." }); }
        catch (BillingConflictException) { return Conflict(new { error = "A subscription request already exists with a different collection method." }); }
        catch (ResponseDeserializationException ex)
        {
            logger.LogWarning("Billing provider returned an unreadable response with status {Status}.", (int)ex.StatusCode);
            return StatusCode((int)ex.StatusCode is >= 400 and < 500 and not (401 or 403 or 429) ? (int)ex.StatusCode : 502,
                new { error = "The billing provider response could not be processed; any submitted request may still be pending." });
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            logger.LogWarning("Billing provider request returned status {Status}.", status);
            return StatusCode(status is >= 400 and < 500 and not (401 or 403 or 429) ? status : status == 429 ? 503 : 502,
                new { error = "The billing provider could not complete the request." });
        }
        catch (WriteResendBlockedException)
        {
            logger.LogWarning("A repeated billing write was blocked; its outcome remains pending.");
            return StatusCode(503, new { error = "Billing is temporarily unavailable; a submitted request may still be pending." });
        }
        catch (SdkException)
        {
            logger.LogWarning("Billing provider unavailable; submitted writes may remain pending.");
            return StatusCode(503, new { error = "Billing is temporarily unavailable; a submitted request may still be pending." });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(504, new { error = "Billing timed out; a submitted request may still be pending." });
        }
        catch (InvalidOperationException)
        {
            logger.LogWarning("Billing provider returned incomplete or unverifiable data.");
            return StatusCode(502, new { error = "Billing data could not be verified." });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (Exception)
        {
            logger.LogError("Billing operation failed; trace {TraceId}. A submitted write may remain pending.", HttpContext.TraceIdentifier);
            return StatusCode(500, new { error = "Billing could not complete the request; a submitted request may still be pending." });
        }
        finally
        {
            logger.LogInformation("Billing operation {Operation} trace {TraceId} completed in {ElapsedMilliseconds} ms.",
                ControllerContext.ActionDescriptor.ActionName, HttpContext.TraceIdentifier, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}
