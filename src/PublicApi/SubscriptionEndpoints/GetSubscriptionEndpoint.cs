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
/// Shows one of the signed-in shopper's subscriptions, including whether it is paid.
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint<IResult, GetSubscriptionRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, MaxioBillingService billing) =>
            {
                return await HandleAsync(new GetSubscriptionRequest(subscriptionId), billing);
            })
            .Produces<GetSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(GetSubscriptionRequest request, MaxioBillingService billing)
    {
        var subscription = await billing.GetSubscriptionAsync(request.SubscriptionId, billing.RequestAborted);
        var response = new GetSubscriptionResponse(request.CorrelationId())
        {
            Subscription = subscription,
            Paid = subscription.Paid
        };
        return Results.Ok(response);
    }
}

public class GetSubscriptionRequest : BaseRequest
{
    public GetSubscriptionRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; set; }
}

public class GetSubscriptionResponse : BaseResponse
{
    public GetSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public GetSubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; }
    public bool Paid { get; set; }
}
