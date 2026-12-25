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

public sealed class SubscribeRequest
{
    public string? ProductHandle { get; set; }
}

[ApiController]
[Authorize(AuthenticationSchemes = "Bearer")]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;

    public SubscriptionsController(SubscriptionService subscriptions, UserManager<ApplicationUser> users,
        ILogger<SubscriptionsController> logger)
    {
        _subscriptions = subscriptions;
        _users = users;
        _logger = logger;
    }

    [HttpGet("api/subscription-plans")]
    public async Task<IActionResult> Plans(CancellationToken ct) =>
        await Execute(async token => Ok(await _subscriptions.Plans(token)), ct);

    [HttpPost("api/subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 256)
            return BadRequest(new { error = "A productHandle of at most 256 characters is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return BadRequest(new { error = "Your account needs an email address." });
        return await Execute(async token => Ok(await _subscriptions.Subscribe(user, request.ProductHandle, token)), ct);
    }

    [HttpGet("api/my-subscriptions")]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return await Execute(async token => Ok(await _subscriptions.Mine(user, token)), ct);
    }

    private async Task<ApplicationUser?> CurrentUser() =>
        User.Identity?.Name is string name ? await _users.FindByNameAsync(name) : null;

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await action(budget.Token); }
        catch (InvalidPlanException) { return BadRequest(new { error = "That plan is not offered." }); }
        catch (BillingPendingException) { return Conflict(new { error = "The billing request is being reconciled. Check your subscriptions again later." }); }
        catch (SdkException ex)
        {
            _logger.LogWarning("Maxio request failed ({ExceptionType}).", ex.GetType().Name);
            return StatusCode(502, new { error = "The billing service is unavailable." });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return StatusCode(504, new { error = "The billing request timed out." });
        }
    }
}
