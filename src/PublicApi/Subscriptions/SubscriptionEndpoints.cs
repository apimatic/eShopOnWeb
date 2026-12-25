using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string ProductHandle);

[ApiController]
[Authorize]
public sealed class SubscriptionController : ControllerBase
{
    private readonly SubscriptionService _billing;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionController> _logger;
    public SubscriptionController(SubscriptionService billing, UserManager<ApplicationUser> users, ILogger<SubscriptionController> logger)
        => (_billing, _users, _logger) = (billing, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(token => _billing.Plans(token), ct);

    [HttpPost("api/subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct)
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return await Execute(token => _billing.Subscribe(user, request.ProductHandle, token), ct);
    }

    [HttpGet("api/my-subscriptions")]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return await Execute(token => _billing.Mine(user, token), ct);
    }

    private Task<ApplicationUser?> CurrentUser() => _users.FindByNameAsync(User.Identity?.Name ?? "");

    private async Task<IActionResult> Execute<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try { return Ok(await action(deadline.Token)); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The selected plan is not available." }); }
        catch (BillingPendingException) { return StatusCode(202, new { status = "pending", message = "The billing request is being reconciled. Check your subscriptions again shortly." }); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return StatusCode(504, new { error = "The billing request timed out." }); }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio request {Method} {Path} returned {Status}", ex.Method, ex.RequestUri.AbsolutePath, (int)ex.StatusCode);
            if (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
                return UnprocessableEntity(new { error = "The billing service could not accept this subscription." });
            return StatusCode(ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests ? 503 : 502, new { error = "The billing service is unavailable." });
        }
        catch (SdkException ex)
        {
            _logger.LogWarning("Maxio request failed with {ErrorType}", ex.GetType().Name);
            return StatusCode(502, new { error = "The billing service is unavailable." });
        }
    }
}
