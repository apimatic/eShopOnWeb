using System;
using System.Net;
using System.Net.Http;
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
public sealed class SubscriptionController : ControllerBase
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionController> _logger;
    public SubscriptionController(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscriptionController> logger) { _service = service; _users = users; _logger = logger; }

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async () => Ok(await _service.Plans(ct)));

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async () =>
    {
        var user = await _users.FindByNameAsync(User.Identity?.Name ?? "");
        return user == null ? Unauthorized() : Ok(await _service.Mine(user, ct));
    });

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async () =>
    {
        var user = await _users.FindByNameAsync(User.Identity?.Name ?? "");
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) return BadRequest(new { error = "A planHandle is required." });
        var (result, error) = await _service.Subscribe(user, request.PlanHandle, ct);
        if (error != null) return error.StartsWith("A previous", StringComparison.Ordinal) ? Conflict(new { error }) : BadRequest(new { error });
        return Ok(result);
    });

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (MaxioException ex)
        {
            _logger.LogWarning("Maxio request failed with status {Status}", (int)ex.Status);
            return StatusCode(ex.Status == HttpStatusCode.UnprocessableEntity ? 422 : 502, new { error = "The billing service could not complete the request." });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            _logger.LogWarning("Billing service unavailable: {ErrorType}", ex.GetType().Name);
            return StatusCode(503, new { error = "The billing service is unavailable. A signup may be pending; check your subscriptions before retrying." });
        }
    }
}

public sealed class SubscribeRequest { public string? PlanHandle { get; set; } }
