using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionEndpointServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
            SubscribeRequest request,
            SubscriptionEndpointServices services) =>
                await HandleAsync(request, services))
            .RequireAuthorization()
            .Produces<SubscriptionSummaryDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(
        SubscribeRequest request,
        SubscriptionEndpointServices services)
    {
        var principal = services.User;
        var cancellationToken = services.CancellationToken;
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.BadRequest(new { message = "productHandle is required." });
        }

        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        var user = await services.UserManager.FindByNameAsync(userName);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscription = await services.SubscriptionService.SubscribeAsync(user, request.ProductHandle, cancellationToken);
            return subscription is null
                ? Results.NotFound(new { message = "The requested plan is not available in the configured Maxio product family." })
                : Results.Ok(subscription);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return SubscriptionEndpointResults.FromException(exception, cancellationToken);
        }
    }
}

public sealed class SubscribeRequest
{
    public string ProductHandle { get; init; } = string.Empty;
}
