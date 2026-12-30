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
/// Cancels one of the signed-in shopper's subscriptions immediately. Canceling an already canceled
/// subscription succeeds and returns it.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, HttpContext, SubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext httpContext, SubscriptionBillingService billing) =>
            {
                return await HandleAsync(new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, httpContext, billing);
            })
            .Produces<CancelSubscriptionResponse>()
            .Produces<BillingErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<BillingErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CancelSubscriptionRequest request, HttpContext httpContext, SubscriptionBillingService billing) =>
        BillingResults.Guard(httpContext, async () =>
        {
            var result = await billing.CancelAsync(httpContext.User, request.SubscriptionId);
            return Results.Ok(new CancelSubscriptionResponse(request.CorrelationId())
            {
                Subscription = SubscriptionDto.From(result.Subscription),
                Canceled = result.Created,
            });
        });
}
