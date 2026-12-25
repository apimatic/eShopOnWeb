using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string PlanHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionEndpoints : ControllerBase
{
    private readonly SubscriptionService _service;
    private readonly ILogger<SubscriptionEndpoints> _logger;
    public SubscriptionEndpoints(SubscriptionService service, ILogger<SubscriptionEndpoints> logger) { _service = service; _logger = logger; }

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans(CancellationToken ct) => Execute(async () => Ok(await _service.Plans(ct)));

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine(CancellationToken ct) => Execute(async () => Ok(await _service.Mine(User.Identity?.Name, ct)));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct) => Execute(async () =>
    {
        var result = await _service.Subscribe(User.Identity?.Name, request.PlanHandle, ct);
        return result.Pending ? StatusCode(202, new { message = "Enrollment is being reconciled. Retry this request later; do not create a new enrollment." }) : Ok(result.Subscription);
    });

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAccessException) { return Unauthorized(); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (MaxioException ex)
        {
            _logger.LogWarning("Maxio request failed with status {Status}", ex.Status);
            return StatusCode(502, new { message = "The billing service could not complete the request." });
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Billing service connection failed: {Type}", ex.GetType().Name);
            return StatusCode(502, new { message = "The billing service is unavailable." });
        }
        catch (TaskCanceledException) { return StatusCode(504, new { message = "The billing service timed out." }); }
    }
}
