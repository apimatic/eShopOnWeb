using System;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", HandleAsync)
            .RequireAuthorization()
            .Produces<SubscriptionPlanDto[]>(StatusCodes.Status200OK)
            .WithTags("Subscriptions");
    }

    private static async Task<IResult> HandleAsync(
        SubscriptionBillingService service,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await service.GetPlansAsync(cancellationToken));
        }
        catch (MaxioApiException)
        {
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "The billing catalog is temporarily unavailable.");
        }
        catch (HttpRequestException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The billing service is temporarily unavailable.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The billing service timed out.");
        }
    }
}
