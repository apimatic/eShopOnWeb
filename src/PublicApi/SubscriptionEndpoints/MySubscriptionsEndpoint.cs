using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MaxioSubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (MaxioSubscriptionBillingService service, HttpContext context) =>
            await HandleAsync(service, context.User, context.RequestAborted))
            .RequireAuthorization()
            .Produces<MySubscriptionsResponse>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioSubscriptionBillingService service) =>
        HandleAsync(service, new ClaimsPrincipal(), CancellationToken.None);

    private static async Task<IResult> HandleAsync(
        MaxioSubscriptionBillingService service,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await service.GetMySubscriptionsAsync(userId, cancellationToken));
        }
        catch (SubscriptionBillingUnavailableException exception)
        {
            return Results.Problem(
                title: "Your subscriptions are temporarily unavailable.",
                detail: exception.Message,
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (SdkException)
        {
            return Results.Problem(
                title: "Your subscriptions are temporarily unavailable.",
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
