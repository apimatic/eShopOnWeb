using System;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionsController : ControllerBase
{
    private readonly MaxioClient _maxio;
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionsController> _logger;

    public SubscriptionsController(MaxioClient maxio, SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscriptionsController> logger)
        => (_maxio, _service, _users, _logger) = (maxio, service, users, logger);

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Run(async () => Ok(await _maxio.Plans(ct)));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 200) return BadRequest(new { error = "A productHandle of at most 200 characters is required." });
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        var result = await _service.Subscribe(user, request.ProductHandle, ct);
        return result == null ? Conflict(new { error = "Enrollment is pending reconciliation; no additional signup was submitted." }) : Ok(result);
    });

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Run(async () =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        return Ok(await _service.Mine(user, ct));
    });

    private async Task<ApplicationUser?> CurrentUser()
    {
        var name = User.FindFirstValue(ClaimTypes.Name);
        return name == null ? null : await _users.FindByNameAsync(name);
    }

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The selected plan is not available." }); }
        catch (MissingEmailException) { return BadRequest(new { error = "The account needs an email address." }); }
        catch (MaxioConfigurationException) { _logger.LogError("Maxio configuration is incomplete or invalid"); return StatusCode(503, new { error = "Subscription billing is unavailable." }); }
        catch (MaxioException ex)
        {
            _logger.LogWarning("Maxio returned HTTP {Status}", (int)ex.Status);
            if (ex.Status == HttpStatusCode.UnprocessableEntity) return UnprocessableEntity(new { error = "Maxio could not accept the subscription." });
            return StatusCode(502, new { error = "Subscription billing is temporarily unavailable." });
        }
        catch (HttpRequestException) { return StatusCode(502, new { error = "Subscription billing is temporarily unavailable." }); }
        catch (TaskCanceledException) { return StatusCode(504, new { error = "Subscription billing timed out. Retry to check the outcome." }); }
    }
}

public sealed class SubscribeRequest { public string? ProductHandle { get; set; } }
