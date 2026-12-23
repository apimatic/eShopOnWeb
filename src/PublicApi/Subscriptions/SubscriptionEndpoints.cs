using System;
using System.Net.Http;
using System.Net;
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
    private readonly SubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    public SubscriptionEndpoints(SubscriptionService subscriptions, UserManager<ApplicationUser> users)
    {
        _subscriptions = subscriptions;
        _users = users;
    }

    [HttpGet("api/subscription-plans")]
    public async Task<IActionResult> Plans(CancellationToken ct) => await Execute(async _ => Ok(await _subscriptions.Plans(ct)));

    [HttpGet("api/my-subscriptions")]
    public async Task<IActionResult> Mine(CancellationToken ct) => await Execute(async user => Ok(await _subscriptions.Mine(user, ct)));

    [HttpPost("api/subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255) return BadRequest(new { error = "A productHandle is required." });
        return await Execute(async user => Ok(await _subscriptions.Subscribe(user, request.ProductHandle, ct)));
    }

    private async Task<IActionResult> Execute(Func<ApplicationUser, Task<IActionResult>> action)
    {
        var name = User.Identity?.Name;
        var user = name == null ? null : await _users.FindByNameAsync(name);
        if (user == null) return Unauthorized();
        try { return await action(user); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The plan is unavailable or requires a payment method, or the account has no email." }); }
        catch (SignupPendingException) { return Conflict(new { error = "The signup is still pending reconciliation. Retry later or contact support." }); }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return UnprocessableEntity(new { error = "The billing service rejected the signup. Contact support if the problem persists." });
        }
        catch (Exception ex) when (ex is MaxioException || ex is HttpRequestException || ex is TaskCanceledException || ex is JsonException)
        {
            return StatusCode(502, new { error = "The billing service could not complete the request. If signup was submitted, retry to check its status." });
        }
    }
}
public class SubscribeRequest { public string ProductHandle { get; set; } = ""; }
