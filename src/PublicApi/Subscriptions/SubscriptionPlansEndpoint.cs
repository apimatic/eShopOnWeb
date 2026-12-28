using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the recurring plans offered by the configured Maxio product family.</summary>
public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (MaxioSubscriptionService service) => await HandleAsync(service))
            .RequireAuthorization("JwtBearer")
            .Produces<SubscriptionPlansResponse>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(MaxioSubscriptionService service)
    {
        try
        {
            return Results.Ok(await service.ListPlansAsync());
        }
        catch (MaxioBillingException exception)
        {
            return MaxioEndpointResults.FromException(exception);
        }
    }
}
