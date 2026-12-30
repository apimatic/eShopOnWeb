using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the calling shopper's subscriptions immediately. Repeating it returns the canceled subscription.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var userName = SubscriberIdentity.UserName(user);
                if (userName is null)
                    return Results.Unauthorized();

                return await HandleAsync(new CancelSubscriptionRequest(subscriptionId, userName, cancellationToken), billing);
            })
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionChangeResponse(request.CorrelationId());

        var subscription = await billing.CancelAsync(request.UserName, request.SubscriptionId, request.CancellationToken);
        response.Subscription = SubscriptionDto.From(subscription);

        return Results.Ok(response);
    }
}

public class CancelSubscriptionRequest : BaseRequest
{
    public CancelSubscriptionRequest(int subscriptionId, string userName, CancellationToken cancellationToken)
    {
        SubscriptionId = subscriptionId;
        UserName = userName;
        CancellationToken = cancellationToken;
    }

    public int SubscriptionId { get; }
    public string UserName { get; }
    public CancellationToken CancellationToken { get; }
}
