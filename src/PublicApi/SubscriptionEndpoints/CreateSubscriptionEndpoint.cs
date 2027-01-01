using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeToPlanRequest, HttpContext>
{
    private readonly PublicApiUserResolver _userResolver;
    private readonly ISubscriptionService _subscriptionService;

    public CreateSubscriptionEndpoint(PublicApiUserResolver userResolver, ISubscriptionService subscriptionService)
    {
        _userResolver = userResolver;
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (SubscribeToPlanRequest request, HttpContext context, CancellationToken cancellationToken) =>
                await HandleAsync(request, context, cancellationToken))
            .RequireAuthorization()
            .Produces<SubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeToPlanRequest request, HttpContext context) =>
        HandleAsync(request, context, CancellationToken.None);

    private async Task<IResult> HandleAsync(SubscribeToPlanRequest request, HttpContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { message = "planHandle is required." });
        }

        var user = await _userResolver.ResolveAsync(context.User);
        if (user == null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscription = await _subscriptionService.SubscribeAsync(user, request.PlanHandle, cancellationToken);
            return Results.Ok(subscription);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.NotFound(new { message = "The requested plan is not available." });
        }
    }
}
