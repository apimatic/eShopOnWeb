using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions owned by the authenticated user. The user is matched to their Maxio
/// customer through the customer reference stored with the user's email address, so the listing
/// reflects Maxio as the billing system of record. Users without a Maxio customer (they have
/// never subscribed) get an empty list.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IMaxioSubscriptionService subscriptionService, ClaimsPrincipal user) =>
            {
                var callerEmail = user.Identity?.Name;
                if (string.IsNullOrWhiteSpace(callerEmail))
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new MySubscriptionsRequest { CallerEmail = callerEmail }, subscriptionService);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, IMaxioSubscriptionService subscriptionService)
    {
        var response = new MySubscriptionsResponse(request.CorrelationId());

        var subscriptions = await subscriptionService.GetCustomerSubscriptionsAsync(request.CallerEmail!);
        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(SubscriptionDto.FromMaxio(subscription));
        }

        return Results.Ok(response);
    }
}