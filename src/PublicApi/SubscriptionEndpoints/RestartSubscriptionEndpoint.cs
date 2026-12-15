using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Restarts one of the signed-in shopper's cancelled subscriptions.
/// </summary>
public class RestartSubscriptionEndpoint : IEndpoint<IResult, RestartSubscriptionRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, MaxioBillingService billing) =>
            {
                return await HandleAsync(new RestartSubscriptionRequest(subscriptionId), billing);
            })
            .Produces<SubscriptionStatusResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(RestartSubscriptionRequest request, MaxioBillingService billing)
    {
        var subscription = await billing.RestartAsync(request.SubscriptionId, billing.RequestAborted);
        return Results.Ok(new SubscriptionStatusResponse(request.CorrelationId())
        {
            Subscription = subscription,
            Paid = subscription.Paid
        });
    }
}

public class RestartSubscriptionRequest : BaseRequest
{
    public RestartSubscriptionRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; set; }
}
