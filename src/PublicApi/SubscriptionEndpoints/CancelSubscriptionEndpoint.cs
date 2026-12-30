using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CancelSubscriptionRequest : SubscriptionRequestBase
{
    public int SubscriptionId { get; set; }
}

/// <summary>
/// Cancels one of the calling shopper's subscriptions, immediately. Idempotent: an already canceled
/// subscription is returned unchanged.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext httpContext, ISubscriptionBillingService billing) =>
            {
                var request = new CancelSubscriptionRequest
                {
                    SubscriptionId = subscriptionId,
                    UserName = httpContext.User.Identity?.Name ?? string.Empty,
                    RequestAborted = httpContext.RequestAborted,
                };
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        if (string.IsNullOrWhiteSpace(request.UserName))
            return Results.Unauthorized();

        var outcome = await billing.CancelAsync(request.UserName, request.SubscriptionId, request.RequestAborted);

        return Results.Ok(new SubscriptionChangeResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.From(outcome.Subscription),
            Changed = outcome.Changed,
        });
    }
}
