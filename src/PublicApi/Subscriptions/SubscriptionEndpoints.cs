using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeRequest { public string ProductHandle { get; set; } = string.Empty; }

[Authorize]
public class SubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult
{
    private readonly SubscriptionService _service;
    public SubscriptionPlansEndpoint(SubscriptionService service) => _service = service;
    [HttpGet("api/subscription-plans")]
    public override async Task<ActionResult> HandleAsync(CancellationToken cancellationToken = default)
    {
        try { return Ok(await _service.Plans(cancellationToken)); }
        catch (Exception e) when (e is MaxioException or HttpRequestException or TaskCanceledException)
        { return StatusCode(502, new { message = "Billing service is unavailable." }); }
    }
}

[Authorize]
public class MySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    public MySubscriptionsEndpoint(SubscriptionService service, UserManager<ApplicationUser> users) { _service = service; _users = users; }
    [HttpGet("api/my-subscriptions")]
    public override async Task<ActionResult> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await _users.FindByNameAsync(User.Identity?.Name ?? string.Empty);
        if (user == null) return Unauthorized();
        try { return Ok(await _service.Mine(user, cancellationToken)); }
        catch (Exception e) when (e is MaxioException or HttpRequestException or TaskCanceledException)
        { return StatusCode(502, new { message = "Billing service is unavailable." }); }
    }
}

[Authorize]
public class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscribeEndpoint> _logger;
    public SubscribeEndpoint(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscribeEndpoint> logger)
    { _service = service; _users = users; _logger = logger; }
    [HttpPost("api/subscriptions")]
    public override async Task<ActionResult> HandleAsync(SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 200)
            return BadRequest(new { message = "A productHandle of at most 200 characters is required." });
        var user = await _users.FindByNameAsync(User.Identity?.Name ?? string.Empty);
        if (user == null) return Unauthorized();
        try
        {
            var result = await _service.Subscribe(user, request.ProductHandle, cancellationToken);
            if (result != null && result.State != "pending") return Ok(result);
            Response.Headers.RetryAfter = "5";
            return StatusCode(202, new { message = "Enrollment is pending reconciliation. Retry this request to check its status.", subscription = result });
        }
        catch (UnknownPlanException) { return BadRequest(new { message = "The selected plan is not available." }); }
        catch (PaymentMethodRequiredException) { return BadRequest(new { message = "This plan requires a payment method; card collection is not supported here." }); }
        catch (MissingEmailException) { return BadRequest(new { message = "Your account needs an email address before subscribing." }); }
        catch (Exception e) when (e is MaxioException or HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("Subscription request could not be completed; Maxio status {Status}", (e as MaxioException)?.StatusCode);
            return StatusCode(502, new { message = "Billing service could not complete the enrollment. Retry to check its status." });
        }
    }
}
