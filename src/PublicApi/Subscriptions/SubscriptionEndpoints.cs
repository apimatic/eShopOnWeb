using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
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
public class SubscriptionEndpoints : ControllerBase
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly SubscriptionService _subscriptions;

    public SubscriptionEndpoints(UserManager<ApplicationUser> users, SubscriptionService subscriptions)
    {
        _users = users;
        _subscriptions = subscriptions;
    }

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async () =>
        Ok(await _subscriptions.Plans(ct)));

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async () =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _subscriptions.Mine(user, ct));
    });

    public record SubscribeRequest(string? ProductHandle);

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest? request, CancellationToken ct) => Execute(async () =>
    {
        if (string.IsNullOrWhiteSpace(request?.ProductHandle) || request.ProductHandle.Length > 200)
            return BadRequest(new { error = "A productHandle of at most 200 characters is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return BadRequest(new { error = "The account needs an email address." });
        var result = await _subscriptions.Enroll(user, request.ProductHandle, ct);
        if (result == null) return NotFound(new { error = "The subscription plan is unavailable." });
        if (result.Pending) return Accepted(new { status = "pending", message = "Enrollment is being reconciled. Check your subscriptions before trying again." });
        return Ok(result.Subscription);
    });

    private Task<ApplicationUser?> CurrentUser() => User.Identity?.Name is string name
        ? _users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            Response.Headers.RetryAfter = "120";
            return StatusCode(503, new { error = "Billing is temporarily rate limited. Try again later." });
        }
        catch (Exception ex) when (ex is MaxioException or HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return StatusCode(502, new { error = "Billing is temporarily unavailable. Check your subscriptions before trying again." });
        }
    }
}
