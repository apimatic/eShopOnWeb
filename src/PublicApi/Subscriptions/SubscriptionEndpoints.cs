using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<IReadOnlyList<PlanDto>>
{
    private readonly SubscriptionService _service;
    public SubscriptionPlansEndpoint(SubscriptionService service) => _service = service;

    [HttpGet("api/subscription-plans")]
    public override async Task<ActionResult<IReadOnlyList<PlanDto>>> HandleAsync(CancellationToken cancellationToken = default)
    {
        try { return Ok(await _service.Plans(cancellationToken)); }
        catch (MaxioUnavailableException ex) { return StatusCode(503, new { error = ex.Message }); }
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class MySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionDto>>
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    public MySubscriptionsEndpoint(SubscriptionService service, UserManager<ApplicationUser> users) { _service = service; _users = users; }

    [HttpGet("api/my-subscriptions")]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionDto>>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = User.Identity?.Name is string name ? await _users.FindByNameAsync(name) : null;
        if (user == null) return Unauthorized();
        try { return Ok(await _service.MySubscriptions(user, cancellationToken)); }
        catch (MaxioUnavailableException ex) { return StatusCode(503, new { error = ex.Message }); }
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDto>
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    public SubscribeEndpoint(SubscriptionService service, UserManager<ApplicationUser> users) { _service = service; _users = users; }

    [HttpPost("api/subscriptions")]
    public override async Task<ActionResult<SubscriptionDto>> HandleAsync(SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var user = User.Identity?.Name is string name ? await _users.FindByNameAsync(name) : null;
        if (user == null) return Unauthorized();
        try { return Ok(await _service.Subscribe(user, request.ProductHandle, cancellationToken)); }
        catch (InvalidPlanException) { return BadRequest(new { error = "Select an available plan that does not require a payment method and ensure your account has an email address." }); }
        catch (EnrollmentPendingException) { return Conflict(new { error = "The enrollment outcome is still being reconciled. Contact support before attempting another enrollment." }); }
        catch (MaxioUnavailableException ex) { return StatusCode(503, new { error = ex.Message }); }
    }
}
