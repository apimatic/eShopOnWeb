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
/// Resumes one of the signed-in shopper's paused subscriptions.
/// </summary>
public class ResumeSubscriptionEndpoint : IEndpoint<IResult, ResumeSubscriptionRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, MaxioBillingService billing) =>
            {
                return await HandleAsync(new ResumeSubscriptionRequest(subscriptionId), billing);
            })
            .Produces<SubscriptionStatusResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ResumeSubscriptionRequest request, MaxioBillingService billing)
    {
        var subscription = await billing.ResumeAsync(request.SubscriptionId, billing.RequestAborted);
        return Results.Ok(new SubscriptionStatusResponse(request.CorrelationId())
        {
            Subscription = subscription,
            Paid = subscription.Paid
        });
    }
}

public class ResumeSubscriptionRequest : BaseRequest
{
    public ResumeSubscriptionRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; set; }
}
