using System;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionCreateEndpoint : IEndpoint<IResult, SubscribeToPlanRequest, SubscriptionEndpointServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
                SubscribeToPlanRequest request,
                SubscriptionEndpointServices endpointServices) =>
            {
                return await HandleAsync(request, endpointServices);
            })
            .RequireAuthorization()
            .Produces<SubscriptionDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscribeToPlanRequest request,
        SubscriptionEndpointServices endpointServices)
    {
        var user = await endpointServices.ResolveCurrentUserAsync();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscription = await endpointServices.SubscriptionService.SubscribeAsync(
                user,
                request.ProductHandle,
                endpointServices.RequestAborted);
            return Results.Ok(subscription);
        }
        catch (MaxioBillingException exception)
        {
            return Results.Problem(statusCode: exception.StatusCode, title: "Subscription could not be created.", detail: exception.Message);
        }
        catch (OperationCanceledException) when (!endpointServices.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status504GatewayTimeout, title: "Subscription could not be created.");
        }
        catch (SdkException)
        {
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Subscription could not be created.");
        }
    }

}
