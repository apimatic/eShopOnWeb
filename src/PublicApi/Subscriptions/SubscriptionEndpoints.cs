using System;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string ProductHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionEndpoints : ControllerBase
{
    private readonly SubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpoints> _logger;
    public SubscriptionEndpoints(SubscriptionService subscriptions, UserManager<ApplicationUser> users, ILogger<SubscriptionEndpoints> logger)
    { _subscriptions = subscriptions; _users = users; _logger = logger; }

    private async Task<ApplicationUser?> CurrentUser()
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return id == null ? null : await _users.FindByIdAsync(id);
    }

    private async Task<IActionResult> Execute(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The selected plan is unavailable or requires a payment method." }); }
        catch (EnrollmentPendingException) { return Conflict(new { error = "The enrollment is being reconciled. Check your subscriptions before contacting support." }); }
        catch (MaxioException ex)
        {
            _logger.LogWarning("Billing request failed with status {Status}.", (int)ex.Status);
            return StatusCode(ex.Status == HttpStatusCode.TooManyRequests ? 503 : 502, new { error = "Billing is temporarily unavailable." });
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException)
        {
            _logger.LogWarning("Billing service could not be reached.");
            return StatusCode(503, new { error = "Billing is temporarily unavailable." });
        }
        catch (Exception ex)
        {
            _logger.LogError("Subscription request failed: {ExceptionType}.", ex.GetType().Name);
            return StatusCode(500, new { error = "The subscription request could not be completed." });
        }
    }

    [HttpGet("api/subscription-plans")]
    public Task<IActionResult> Plans() => Execute(async () =>
        await CurrentUser() is null ? Unauthorized() : Ok(await _subscriptions.Plans()));

    [HttpPost("api/subscriptions")]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request) => Execute(async () =>
    {
        var user = await CurrentUser();
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255) return BadRequest();
        return Ok(await _subscriptions.Subscribe(user, request.ProductHandle));
    });

    [HttpGet("api/my-subscriptions")]
    public Task<IActionResult> Mine() => Execute(async () =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _subscriptions.Mine(user));
    });
}
