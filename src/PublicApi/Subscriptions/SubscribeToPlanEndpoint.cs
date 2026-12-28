using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Creates a Maxio subscription for the authenticated eShop shopper.</summary>
public sealed class SubscribeToPlanEndpoint : IEndpoint<IResult, SubscribeToPlanRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (SubscribeToPlanRequest request, MaxioSubscriptionService service) =>
                await HandleAsync(request, service))
            .RequireAuthorization("JwtBearer")
            .Produces<SubscribeToPlanResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeToPlanResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status202Accepted)
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscribeToPlanRequest request, MaxioSubscriptionService service)
    {
        try
        {
            var operation = await service.SubscribeAsync(request);
            if (operation.IsPending)
            {
                return Results.Accepted("/api/my-subscriptions", new { status = "pending" });
            }

            var subscription = operation.Subscription!;
            if (subscription.IsExisting)
            {
                return Results.Ok(subscription);
            }

            return Results.Created("/api/my-subscriptions", subscription);
        }
        catch (MaxioBillingException exception)
        {
            return MaxioEndpointResults.FromException(exception);
        }
    }
}
