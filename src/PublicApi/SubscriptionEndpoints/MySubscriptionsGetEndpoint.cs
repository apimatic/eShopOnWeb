using System;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsGetEndpoint : IEndpoint<IResult, SubscriptionEndpointServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (SubscriptionEndpointServices endpointServices) =>
            {
                return await HandleAsync(endpointServices);
            })
            .RequireAuthorization()
            .Produces<MySubscriptionsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionEndpointServices endpointServices)
    {
        var user = await endpointServices.ResolveCurrentUserAsync();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await endpointServices.SubscriptionService.GetMySubscriptionsAsync(
                user,
                endpointServices.RequestAborted));
        }
        catch (MaxioBillingException exception)
        {
            return Results.Problem(statusCode: exception.StatusCode, title: "Subscriptions are unavailable.", detail: exception.Message);
        }
        catch (OperationCanceledException) when (!endpointServices.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status504GatewayTimeout, title: "Subscriptions are unavailable.");
        }
        catch (SdkException)
        {
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Subscriptions are unavailable.");
        }
    }
}
