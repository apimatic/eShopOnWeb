using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class ListSubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<ListSubscriptionPlansResponse>
{
    private readonly ISubscriptionService _subscriptions;
    public ListSubscriptionPlansEndpoint(ISubscriptionService subscriptions) => _subscriptions = subscriptions;

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Lists the subscription plans on offer", OperationId = "subscriptions.plans", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListSubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var response = new ListSubscriptionPlansResponse();
        response.Plans.AddRange(await _subscriptions.ListPlansAsync(cancellationToken));
        return response;
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    public SubscribeEndpoint(ISubscriptionService subscriptions, UserManager<ApplicationUser> users) { _subscriptions = subscriptions; _users = users; }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribes the caller to a plan (idempotent per user and plan)", OperationId = "subscriptions.subscribe", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionResponse>> HandleAsync([FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var caller = await CallerResolver.ResolveAsync(User, _users, cancellationToken);
        if (caller is null) return Unauthorized();
        var response = new SubscriptionResponse(request.CorrelationId())
        {
            Subscription = await _subscriptions.SubscribeAsync(caller, request.PlanHandle, cancellationToken)
        };
        return response;
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class ListMySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<ListMySubscriptionsResponse>
{
    private readonly ISubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    public ListMySubscriptionsEndpoint(ISubscriptionService subscriptions, UserManager<ApplicationUser> users) { _subscriptions = subscriptions; _users = users; }

    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists the caller's subscriptions", OperationId = "subscriptions.mine", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListMySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var caller = await CallerResolver.ResolveAsync(User, _users, cancellationToken);
        if (caller is null) return Unauthorized();
        var result = await _subscriptions.ListSubscriptionsAsync(caller, cancellationToken);
        var response = new ListMySubscriptionsResponse { Truncated = result.Truncated };
        response.Subscriptions.AddRange(result.Subscriptions);
        return response;
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SwitchSubscriptionPlanEndpoint : EndpointBaseAsync.WithRequest<SwitchSubscriptionPlanRequest>.WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    public SwitchSubscriptionPlanEndpoint(ISubscriptionService subscriptions, UserManager<ApplicationUser> users) { _subscriptions = subscriptions; _users = users; }

    [HttpPost("api/subscriptions/{subscriptionId}/switch")]
    [SwaggerOperation(Summary = "Moves one of the caller's subscriptions to another plan", OperationId = "subscriptions.switch", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionResponse>> HandleAsync([FromRoute] SwitchSubscriptionPlanRequest request, CancellationToken cancellationToken = default)
    {
        var caller = await CallerResolver.ResolveAsync(User, _users, cancellationToken);
        if (caller is null) return Unauthorized();
        return new SubscriptionResponse(request.CorrelationId())
        {
            Subscription = await _subscriptions.SwitchPlanAsync(caller, request.SubscriptionId, request.Body?.PlanHandle ?? string.Empty, cancellationToken)
        };
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class CancelSubscriptionEndpoint : EndpointBaseAsync.WithRequest<CancelSubscriptionRequest>.WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;
    public CancelSubscriptionEndpoint(ISubscriptionService subscriptions, UserManager<ApplicationUser> users) { _subscriptions = subscriptions; _users = users; }

    [HttpPost("api/subscriptions/{subscriptionId}/cancel")]
    [SwaggerOperation(Summary = "Cancels one of the caller's subscriptions", OperationId = "subscriptions.cancel", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionResponse>> HandleAsync([FromRoute] CancelSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var caller = await CallerResolver.ResolveAsync(User, _users, cancellationToken);
        if (caller is null) return Unauthorized();
        return new SubscriptionResponse(request.CorrelationId())
        {
            Subscription = await _subscriptions.CancelAsync(caller, request.SubscriptionId, cancellationToken)
        };
    }
}
