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
/// Pauses one of the signed-in shopper's subscriptions.
/// </summary>
public class PauseSubscriptionEndpoint : IEndpoint<IResult, PauseSubscriptionRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, MaxioBillingService billing) =>
            {
                return await HandleAsync(new PauseSubscriptionRequest(subscriptionId), billing);
            })
            .Produces<SubscriptionStatusResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(PauseSubscriptionRequest request, MaxioBillingService billing)
    {
        var subscription = await billing.PauseAsync(request.SubscriptionId, billing.RequestAborted);
        return Results.Ok(new SubscriptionStatusResponse(request.CorrelationId())
        {
            Subscription = subscription,
            Paid = subscription.Paid
        });
    }
}

public class PauseSubscriptionRequest : BaseRequest
{
    public PauseSubscriptionRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; set; }
}

public class SubscriptionStatusResponse : BaseResponse
{
    public SubscriptionStatusResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionStatusResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; }
    public bool Paid { get; set; }
}
