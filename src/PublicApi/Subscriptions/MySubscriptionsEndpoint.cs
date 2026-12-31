using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsEndpointRequest>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (
                HttpContext httpContext,
                MaxioSubscriptionService service,
                UserManager<ApplicationUser> userManager,
                ILogger<MySubscriptionsEndpoint> logger,
                CancellationToken cancellationToken) =>
            await HandleAsync(new MySubscriptionsEndpointRequest(httpContext, service, userManager, logger, cancellationToken)))
            .RequireAuthorization()
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MySubscriptionsEndpointRequest request) =>
        SubscriptionEndpointExecution.RunAsync(
            request.HttpContext,
            request.CancellationToken,
            async requestToken =>
            {
                var user = await SubscribeEndpoint.ResolveUserAsync(request.HttpContext, request.UserManager);
                return Results.Ok(await request.Service.GetMySubscriptionsAsync(
                    user,
                    request.HttpContext.TraceIdentifier,
                    requestToken));
            },
            request.Logger);
}

public sealed record MySubscriptionsEndpointRequest(
    HttpContext HttpContext,
    MaxioSubscriptionService Service,
    UserManager<ApplicationUser> UserManager,
    ILogger<MySubscriptionsEndpoint> Logger,
    CancellationToken CancellationToken);
