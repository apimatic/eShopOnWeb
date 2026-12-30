using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsEndpointRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (
                HttpContext context,
                ISubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                return await HandleAsync(new MySubscriptionsEndpointRequest(userId, cancellationToken), billingService);
            })
            .RequireAuthorization()
            .Produces<SubscriptionDto[]>()
            .ProducesProblem(502)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsEndpointRequest request, ISubscriptionBillingService billingService)
    {
        if (request.UserId is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await billingService.GetMySubscriptionsAsync(request.UserId, request.CancellationToken));
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.FromException(exception);
        }
    }
}

public sealed record MySubscriptionsEndpointRequest(string? UserId, CancellationToken CancellationToken);
