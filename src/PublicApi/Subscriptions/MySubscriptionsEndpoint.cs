using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Returns the authenticated eShop shopper's current Maxio subscriptions.</summary>
public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (MaxioSubscriptionService service) => await HandleAsync(service))
            .RequireAuthorization("JwtBearer")
            .Produces<MySubscriptionsResponse>()
            .Produces(StatusCodes.Status202Accepted)
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(MaxioSubscriptionService service)
    {
        try
        {
            var result = await service.ListMySubscriptionsAsync();
            return result.IsPending
                ? Results.Accepted("/api/my-subscriptions", new { status = "pending" })
                : Results.Ok(result.Response);
        }
        catch (MaxioBillingException exception)
        {
            return MaxioEndpointResults.FromException(exception);
        }
    }
}
