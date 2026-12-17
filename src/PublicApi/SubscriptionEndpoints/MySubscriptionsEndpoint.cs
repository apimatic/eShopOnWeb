using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List subscriptions for the authenticated shopper
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsQuery, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext httpContext, IMaxioBillingService billingService, CancellationToken cancellationToken) =>
            {
                var subscriber = SubscriberIdentity.FromClaimsPrincipal(httpContext.User);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new MySubscriptionsQuery(subscriber.CustomerReference), billingService, cancellationToken);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MySubscriptionsQuery query, IMaxioBillingService billingService)
    {
        return HandleAsync(query, billingService, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        MySubscriptionsQuery query,
        IMaxioBillingService billingService,
        CancellationToken cancellationToken)
    {
        var subscriptions = await billingService.GetSubscriptionsAsync(query.CustomerReference, cancellationToken);
        var response = new ListMySubscriptionsResponse();
        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromModel));
        return Results.Ok(response);
    }
}
