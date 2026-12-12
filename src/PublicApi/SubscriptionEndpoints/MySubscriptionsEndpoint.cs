using System.Linq;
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
/// List the calling user's subscriptions (plan, price, state, next billing date), read live from Maxio
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriberResolver subscribers, ISubscriptionBillingService billing,
                CancellationToken requestAborted) =>
            {
                Subscriber? subscriber;
                try
                {
                    subscriber = await subscribers.ResolveAsync(user);
                }
                catch (BillingException ex)
                {
                    return BillingErrorResponse.From(ex);
                }

                if (subscriber is null)
                {
                    return BillingErrorResponse.Unauthorized();
                }

                return await HandleAsync(new ListMySubscriptionsRequest(subscriber, requestAborted), billing);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces<BillingErrorResponse>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionBillingService billing)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());
        try
        {
            var list = await billing.GetSubscriptionsAsync(request.Subscriber, request.RequestAborted);
            response.Subscriptions.AddRange(list.Subscriptions.Select(s => s.ToDto()));
            return Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return BillingErrorResponse.From(ex);
        }
    }
}
