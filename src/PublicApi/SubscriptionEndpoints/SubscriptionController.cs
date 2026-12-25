using System;
using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionController(SubscriptionService subscriptions, UserManager<ApplicationUser> users, ILogger<SubscriptionController> logger) : ControllerBase
{
    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans([FromQuery] int page = 1) => Execute(async ct => Ok(await subscriptions.Plans(ct, page)));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request) => Execute(async ct =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        var result = await subscriptions.Subscribe(user, request.ProductHandle ?? "", ct);
        return result.Pending ? Accepted(result) : Ok(result);
    });

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine([FromQuery] int page = 1) => Execute(async ct =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await subscriptions.Mine(user, ct, page));
    });

    private Task<ApplicationUser?> CurrentUser()
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return string.IsNullOrWhiteSpace(id) ? Task.FromResult<ApplicationUser?>(null) : users.FindByIdAsync(id);
    }

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var elapsed = Stopwatch.StartNew();
        try { return await action(timeout.Token); }
        catch (BillingProblem ex) { return StatusCode(ex.Status, new { error = ex.Message }); }
        catch (ApiException ex)
        {
            logger.LogWarning("Billing provider returned HTTP {Status}; trace {TraceId}.", (int)ex.StatusCode, HttpContext.TraceIdentifier);
            var status = ex.StatusCode == HttpStatusCode.TooManyRequests ? 503 : ex.StatusCode == HttpStatusCode.UnprocessableEntity ? 422 : 502;
            return StatusCode(status, new { error = "The billing service could not process the request." });
        }
        catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested) { return StatusCode(504, new { error = "The billing service timed out." }); }
        catch (SdkException ex)
        {
            logger.LogWarning("Billing service unavailable ({FailureType}); trace {TraceId}.", ex.GetType().Name, HttpContext.TraceIdentifier);
            return StatusCode(502, new { error = "The billing service is unavailable." });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError("Billing request failed ({FailureType}); trace {TraceId}.", ex.GetType().Name, HttpContext.TraceIdentifier);
            return StatusCode(500, new { error = "The billing request could not be completed." });
        }
        finally
        {
            logger.LogInformation("Billing endpoint {Endpoint} finished in {ElapsedMs} ms; trace {TraceId}.",
                HttpContext.GetEndpoint()?.DisplayName, elapsed.ElapsedMilliseconds, HttpContext.TraceIdentifier);
        }
    }
}

public sealed class SubscribeRequest { public string? ProductHandle { get; set; } }
