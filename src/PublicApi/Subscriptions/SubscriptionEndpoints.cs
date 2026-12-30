using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionController : ControllerBase
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionController> _logger;

    public SubscriptionController(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscriptionController> logger)
        => (_service, _users, _logger) = (service, users, logger);

    [HttpGet("api/subscription-plans")]
    public async Task<IActionResult> Plans(CancellationToken ct) => await Execute(async token => Ok(await _service.Plans(token)), ct);

    [HttpPost("api/subscriptions")]
    public async Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) return BadRequest(new { error = "planHandle is required." });
        return await Execute(async token =>
        {
            var user = await CurrentUser();
            if (user == null) return Unauthorized();
            var result = await _service.Enroll(user, request.PlanHandle, token);
            return result.Pending ? Accepted(new { status = "pending", message = "The billing request is being reconciled." }) : Ok(result.Subscription);
        }, ct);
    }

    [HttpGet("api/my-subscriptions")]
    public async Task<IActionResult> Mine(CancellationToken ct) => await Execute(async token =>
    {
        var user = await CurrentUser();
        return user == null ? Unauthorized() : Ok(await _service.Mine(user, token));
    }, ct);

    private Task<ApplicationUser?> CurrentUser() => User.Identity?.Name is string name
        ? _users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);

    private async Task<IActionResult> Execute(Func<CancellationToken, Task<IActionResult>> action, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await action(timeout.Token); }
        catch (InvalidPlanException) { return BadRequest(new { error = "The selected plan is not available." }); }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var details))
        {
            return UnprocessableEntity(new { errors = details.Errors });
        }
        catch (SdkException ex)
        {
            _logger.LogWarning("Billing provider request failed: {Failure}", ex.GetType().Name);
            return StatusCode(502, new { error = "The billing service is unavailable." });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return StatusCode(504, new { error = "The billing service timed out." });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("Billing operation could not be completed: {Failure}", ex.GetType().Name);
            return StatusCode(502, new { error = "The billing service could not complete the request." });
        }
    }
}
