using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, SubscriptionApiContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (SubscriptionApiContext context) =>
                await HandleAsync(new SubscriptionPlansRequest(), context))
            .RequireAuthorization()
            .Produces<SubscriptionPlanDto[]>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlansRequest request, SubscriptionApiContext context)
    {
        try
        {
            var plans = await context.Subscriptions.GetPlansAsync(context.CancellationToken);
            return Results.Ok(plans);
        }
        catch (MaxioApiException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Billing service unavailable",
                detail: "Subscription plans could not be loaded from the billing provider.");
        }
        catch (System.InvalidOperationException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Subscription billing is not configured");
        }
    }
}

public sealed class SubscriptionPlansRequest
{
}
