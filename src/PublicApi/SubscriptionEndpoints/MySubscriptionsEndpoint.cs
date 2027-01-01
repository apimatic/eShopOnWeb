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
            ClaimsPrincipal principal,
            ISubscriptionBillingService service,
            CancellationToken cancellationToken) =>
                await HandleAsync(new MySubscriptionsEndpointRequest(principal.Identity?.Name, cancellationToken), service))
            .RequireAuthorization("MaxioJwt")
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsEndpointRequest request, ISubscriptionBillingService service)
    {
        if (string.IsNullOrWhiteSpace(request.UserName))
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await service.GetMySubscriptionsAsync(request.UserName, request.CancellationToken));
        }
        catch (System.Exception exception) when (SubscriptionEndpointErrors.IsHandled(exception))
        {
            return SubscriptionEndpointErrors.ToResult(exception);
        }
    }
}

public sealed record MySubscriptionsEndpointRequest(string? UserName, CancellationToken CancellationToken);
