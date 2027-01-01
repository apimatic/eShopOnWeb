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

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionEndpointServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (
            SubscriptionEndpointServices services) =>
                await HandleAsync(services))
            .RequireAuthorization()
            .Produces<SubscriptionSummaryDto[]>(StatusCodes.Status200OK)
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(
        SubscriptionEndpointServices services)
    {
        var principal = services.User;
        var cancellationToken = services.CancellationToken;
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
            return Results.Ok(await services.SubscriptionService.ListMySubscriptionsAsync(user.Id, cancellationToken));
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
