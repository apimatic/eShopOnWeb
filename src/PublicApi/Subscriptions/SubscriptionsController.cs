using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscribeRequest
{
    public string? ProductHandle { get; set; }
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionsController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly MaxioClient _maxio;
    private readonly SubscriptionService _service;
    private readonly ILogger<SubscriptionsController> _logger;
    public SubscriptionsController(UserManager<ApplicationUser> users, MaxioClient maxio, SubscriptionService service, ILogger<SubscriptionsController> logger)
        => (_users, _maxio, _service, _logger) = (users, maxio, service, logger);

    private async Task<ApplicationUser?> CurrentUser() => User.Identity?.Name is { } name ? await _users.FindByNameAsync(name) : null;

    [HttpGet("api/subscription-plans")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Plans(CancellationToken ct)
    {
        if (await CurrentUser() == null) return Unauthorized();
        try { return Ok(await _maxio.Plans(ct)); }
        catch (MaxioException ex) { _logger.LogWarning("Maxio plan request failed with status {Status}", ex.StatusCode); return StatusCode(502, new { error = ex.Message }); }
    }

    [HttpPost("api/subscriptions")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct)
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        try
        {
            var result = await _service.Subscribe(user, request.ProductHandle ?? "", ct);
            if (result.Subscription != null) return Ok(result.Subscription);
            if (result.Error!.Contains("pending reconciliation", StringComparison.Ordinal)) return Conflict(new { error = result.Error });
            return BadRequest(new { error = result.Error });
        }
        catch (MaxioException ex) { _logger.LogWarning("Maxio subscription request failed with status {Status}", ex.StatusCode); return StatusCode(502, new { error = ex.Message }); }
    }

    [HttpGet("api/my-subscriptions")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        try { return Ok(await _service.Mine(user, ct)); }
        catch (MaxioException ex) { _logger.LogWarning("Maxio subscription list failed with status {Status}", ex.StatusCode); return StatusCode(502, new { error = ex.Message }); }
    }
}
