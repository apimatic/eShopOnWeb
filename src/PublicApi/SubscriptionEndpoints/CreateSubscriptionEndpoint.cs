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

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
                SubscribeRequest request,
                SubscriptionService subscriptionService,
                CancellationToken cancellationToken,
                ILogger<CreateSubscriptionEndpoint> logger) =>
            await HandleAsync(request, subscriptionService, cancellationToken, logger))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>(StatusCodes.Status200OK)
            .WithTags("Subscriptions");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionService subscriptionService) =>
        HandleAsync(request, subscriptionService, CancellationToken.None, NullLogger<CreateSubscriptionEndpoint>.Instance);

    private static async Task<IResult> HandleAsync(
        SubscribeRequest request,
        SubscriptionService subscriptionService,
        CancellationToken cancellationToken,
        ILogger<CreateSubscriptionEndpoint> logger)
    {
        try
        {
            var result = await subscriptionService.SubscribeAsync(request, cancellationToken);
            return result.Created
                ? Results.Created("/api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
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
