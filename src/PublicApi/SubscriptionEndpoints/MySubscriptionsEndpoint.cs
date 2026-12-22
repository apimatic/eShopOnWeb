using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Returns the subscriptions belonging to the authenticated user, sourced from Maxio.
/// Reflects the plan, price, state and next billing date of each subscription.
/// JWT-authenticated.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionService service) =>
            {
                return await HandleAsync(service);
            })
            .Produces<MySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints")
            .WithName("MySubscriptions");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service)
    {
        try
        {
            var response = await service.GetMySubscriptionsAsync();
            return Results.Ok(response);
        }
        catch (Exception ex)
        {
            return SubscriptionExceptionMappings.ToResult(ex);
        }
    }
}