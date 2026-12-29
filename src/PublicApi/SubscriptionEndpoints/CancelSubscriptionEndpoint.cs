using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CancelSubscriptionRequest : BaseRequest
{
    [FromRoute] public long SubscriptionId { get; set; }
}

/// <summary>Cancels one of the caller's subscriptions</summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class CancelSubscriptionEndpoint : EndpointBaseAsync
    .WithRequest<CancelSubscriptionRequest>
    .WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;

    public CancelSubscriptionEndpoint(ISubscriptionService subscriptions, UserManager<ApplicationUser> users)
    {
        _subscriptions = subscriptions;
        _users = users;
    }

    [HttpPost("api/subscriptions/{subscriptionId}/cancel")]
    [SwaggerOperation(Summary = "Cancels a subscription", OperationId = "subscriptions.cancel", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionResponse>> HandleAsync(CancelSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var who = await SubscriptionEndpointSupport.ResolveAsync(User, _users);
        if (who is null) return Unauthorized();
        try
        {
            var sub = await _subscriptions.CancelAsync(who, request.SubscriptionId, cancellationToken);
            return new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionDto.From(sub) };
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
