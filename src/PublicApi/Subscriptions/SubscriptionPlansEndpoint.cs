using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansEndpointRequest>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (
                HttpContext httpContext,
                MaxioSubscriptionService service,
                ILogger<SubscriptionPlansEndpoint> logger,
                CancellationToken cancellationToken) =>
            await HandleAsync(new SubscriptionPlansEndpointRequest(httpContext, service, logger, cancellationToken)))
            .RequireAuthorization()
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionPlansEndpointRequest request) =>
        SubscriptionEndpointExecution.RunAsync(
            request.HttpContext,
            request.CancellationToken,
            async requestToken => Results.Ok(await request.Service.GetAvailablePlansAsync(request.HttpContext.TraceIdentifier, requestToken)),
            request.Logger);
}

public sealed record SubscriptionPlansEndpointRequest(
    HttpContext HttpContext,
    MaxioSubscriptionService Service,
    ILogger<SubscriptionPlansEndpoint> Logger,
    CancellationToken CancellationToken);
