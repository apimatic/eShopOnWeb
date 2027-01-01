using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string? ProductHandle);

[ApiController]
[Authorize(AuthenticationSchemes = "Bearer")]
public class SubscriptionEndpoints : ControllerBase
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpoints> _logger;

    public SubscriptionEndpoints(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger)
    { _service = service; _users = users; _logger = logger; }

    private Task<ApplicationUser?> CallerAsync() => _users.FindByNameAsync(User.Identity?.Name ?? "");

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async () => Ok(await _service.PlansAsync(ct)));

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async () =>
    {
        var user = await CallerAsync();
        return user == null ? Unauthorized() : Ok(await _service.ListAsync(user, ct));
    });

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 200) return BadRequest(new { error = "A productHandle is required." });
        var user = await CallerAsync();
        return user == null ? Unauthorized() : Ok(await _service.SubscribeAsync(user, request.ProductHandle, ct));
    });

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (UnknownPlanException) { return BadRequest(new { error = "The plan is not available." }); }
        catch (EnrollmentPendingException) { return Conflict(new { error = "Enrollment is pending reconciliation. Retry later or contact support." }); }
        catch (Exception ex) when (ex is MaxioException or HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("Maxio request failed: {FailureType}", ex.GetType().Name);
            return StatusCode(502, new { error = "The billing service is unavailable or the enrollment outcome is unknown. Check your subscriptions before retrying." });
        }
        catch (Exception ex)
        {
            _logger.LogError("Subscription request failed: {FailureType}", ex.GetType().Name);
            return StatusCode(500, new { error = "The subscription request could not be completed." });
        }
    }
}
