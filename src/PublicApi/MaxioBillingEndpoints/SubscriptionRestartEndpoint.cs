using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBillingEndpoints;

/// <summary>
/// Restart one of the signed-in shopper's canceled subscriptions.
/// </summary>
public class SubscriptionRestartEndpoint : IEndpoint<IResult, int, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, MaxioBillingService billing) => await HandleAsync(subscriptionId, billing))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, MaxioBillingService billing)
    {
        var subscription = await billing.RestartAsync(subscriptionId, billing.RequestAborted);
        return Results.Ok(subscription);
    }
}
