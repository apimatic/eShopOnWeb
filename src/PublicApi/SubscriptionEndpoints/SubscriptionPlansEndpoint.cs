using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (
                SubscriptionService subscriptionService,
                CancellationToken cancellationToken,
                ILogger<SubscriptionPlansEndpoint> logger) =>
            await HandleAsync(subscriptionService, cancellationToken, logger))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .Produces<SubscriptionPlan[]>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscriptionService subscriptionService)
    {
        return await HandleAsync(subscriptionService, CancellationToken.None, NullLogger<SubscriptionPlansEndpoint>.Instance);
    }

    private static async Task<IResult> HandleAsync(
        SubscriptionService subscriptionService,
        CancellationToken cancellationToken,
        ILogger<SubscriptionPlansEndpoint> logger)
    {
        try
        {
            return Results.Ok(await subscriptionService.GetPlansAsync(cancellationToken));
        }
        catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (System.Exception exception)
        {
            return SubscriptionEndpointResults.FromException(exception, logger);
        }
    }
}
