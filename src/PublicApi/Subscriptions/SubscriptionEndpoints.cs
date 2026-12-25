using System;
using System.Net.Http;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeRequest { public string? ProductHandle { get; set; } }

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionEndpoints : ControllerBase
{
    private readonly MaxioClient _maxio;
    private readonly SubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpoints> _logger;
    public SubscriptionEndpoints(MaxioClient maxio, SubscriptionService subscriptions, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger)
        => (_maxio, _subscriptions, _users, _logger) = (maxio, subscriptions, users, logger);

    private async Task<ApplicationUser?> CurrentUser() => User.Identity?.Name is string name ? await _users.FindByNameAsync(name) : null;

    [HttpGet("api/subscription-plans")]
    public async Task<IActionResult> Plans(CancellationToken ct) => await Execute(async () =>
    {
        var plans = await _maxio.Plans(ct);
        var currency = await _maxio.SiteCurrency(ct);
        return Ok(plans.Select(p => new { p.Name, p.Handle, p.Description, p.PriceInCents, Currency = currency, p.Interval, p.IntervalUnit }));
    });

    [HttpPost("api/subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 200) return BadRequest(new { error = "A productHandle is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return await Execute(async () => Ok(await _subscriptions.Subscribe(user, request.ProductHandle, ct)));
    }

    [HttpGet("api/my-subscriptions")]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return await Execute(async () => Ok(await _subscriptions.Mine(user, ct)));
    }

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (UnknownPlanException) { return BadRequest(new { error = "The selected plan is unavailable." }); }
        catch (EnrollmentPendingException) { return Conflict(new { error = "Enrollment is pending reconciliation; retry later." }); }
        catch (EnrollmentRejectedException) { return UnprocessableEntity(new { error = "Maxio rejected the enrollment. Contact support before retrying." }); }
        catch (MaxioException ex) { _logger.LogWarning("Maxio request failed with status {StatusCode}", (int)ex.StatusCode); return StatusCode(502, new { error = "The billing service is unavailable." }); }
        catch (HttpRequestException) { _logger.LogWarning("Maxio request failed due to a network error."); return StatusCode(502, new { error = "The billing service is unavailable." }); }
        catch (TaskCanceledException) { return StatusCode(503, new { error = "The billing request timed out or was canceled." }); }
    }
}
