using System;
using System.ComponentModel.DataAnnotations;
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
    [Required, StringLength(200, MinimumLength = 1)]
    public string ProductHandle { get; set; } = "";
}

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
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async token => Ok(await _billing.PlansAsync(token)), ct);

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _billing.MineAsync(user, token));
    }, ct);

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async token =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _billing.SubscribeAsync(user, request.ProductHandle, token));
    }, ct);

    private Task<ApplicationUser?> CurrentUser() => _users.FindByNameAsync(User.Identity?.Name ?? "");

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await action(deadline.Token); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The selected plan is unavailable." }); }
        catch (BillingPendingException) { return Conflict(new { error = "The billing operation is still being reconciled. Check your subscriptions before trying again." }); }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio request failed with status {StatusCode}", (int)ex.StatusCode);
            return StatusCode(502, new { error = "The billing provider could not complete the request." });
        }
        catch (SdkException) { _logger.LogWarning("Maxio request failed without a usable response."); return StatusCode(502, new { error = "The billing provider is unavailable." }); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(504, new { error = "The billing request timed out." }); }
    }
}
