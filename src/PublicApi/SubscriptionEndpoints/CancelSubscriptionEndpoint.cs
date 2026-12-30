using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the caller's subscriptions immediately
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ClaimsPrincipal, SubscriptionFacade>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionFacade facade) =>
                await HandleAsync(new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, user, facade))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CancelSubscriptionRequest request, ClaimsPrincipal user, SubscriptionFacade facade) =>
        facade.CancelAsync(user, request.SubscriptionId, s => Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = s }));
}

public class CancelSubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
}
