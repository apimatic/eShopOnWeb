using System;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansListEndpoint : IEndpoint<IResult, SubscriptionEndpointServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (SubscriptionEndpointServices endpointServices) =>
            {
                return await HandleAsync(endpointServices);
            })
            .RequireAuthorization()
            .Produces<SubscriptionPlansResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionEndpointServices endpointServices)
    {
        if (endpointServices.User?.Identity?.IsAuthenticated != true)
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await endpointServices.SubscriptionService.GetPlansAsync(endpointServices.RequestAborted));
        }
        catch (MaxioBillingException exception)
        {
            return Results.Problem(statusCode: exception.StatusCode, title: "Subscription plans are unavailable.", detail: exception.Message);
        }
        catch (OperationCanceledException) when (!endpointServices.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status504GatewayTimeout, title: "Subscription plans are unavailable.");
        }
        catch (SdkException)
        {
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Subscription plans are unavailable.");
        }
    }
}
