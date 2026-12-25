using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly SubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    public SubscriptionsController(SubscriptionService subscriptions, UserManager<ApplicationUser> users) { _subscriptions = subscriptions; _users = users; }

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async () => Ok(await _subscriptions.Plans(ct)));

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async () =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _subscriptions.Mine(user, ct));
    });

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async () =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        var subscription = await _subscriptions.Subscribe(user, request, ct);
        return subscription == null ? Accepted(new { message = "Enrollment is pending reconciliation. Retry this request later or contact support." }) : Ok(subscription);
    });

    private Task<ApplicationUser?> CurrentUser() => User.Identity?.Name is { } name ? _users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (MaxioException e) { return StatusCode(e.StatusCode, new { message = e.Message }); }
        catch (SubscriptionRequestException e) { return StatusCode(e.StatusCode, new { message = e.Message }); }
    }
}
