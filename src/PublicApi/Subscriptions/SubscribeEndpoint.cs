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

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeEndpointRequest>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
                SubscribeToPlanRequest request,
                HttpContext httpContext,
                MaxioSubscriptionService service,
                UserManager<ApplicationUser> userManager,
                ILogger<SubscribeEndpoint> logger,
                CancellationToken cancellationToken) =>
            await HandleAsync(new SubscribeEndpointRequest(request, httpContext, service, userManager, logger, cancellationToken)))
            .RequireAuthorization()
            .Produces<SubscriptionEnrollmentResponse>()
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeEndpointRequest request) =>
        SubscriptionEndpointExecution.RunAsync(
            request.HttpContext,
            request.CancellationToken,
            async requestToken =>
            {
                var user = await ResolveUserAsync(request.HttpContext, request.UserManager);
                var response = await request.Service.SubscribeAsync(
                    user,
                    request.Body.PlanHandle,
                    request.HttpContext.TraceIdentifier,
                    requestToken);
                return response.Status == "pending"
                    ? Results.Accepted("/api/my-subscriptions", response)
                    : Results.Ok(response);
            },
            request.Logger);

    internal static async Task<ApplicationUser> ResolveUserAsync(HttpContext httpContext, UserManager<ApplicationUser> userManager)
    {
        var userName = httpContext.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new MaxioBillingException(StatusCodes.Status401Unauthorized, "The authenticated account could not be resolved.");
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            throw new MaxioBillingException(StatusCodes.Status401Unauthorized, "The authenticated account could not be resolved.");
        }

        return user;
    }
}

public sealed record SubscribeEndpointRequest(
    SubscribeToPlanRequest Body,
    HttpContext HttpContext,
    MaxioSubscriptionService Service,
    UserManager<ApplicationUser> UserManager,
    ILogger<SubscribeEndpoint> Logger,
    CancellationToken CancellationToken);
