using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeEndpointRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
            SubscribeRequest request,
            ClaimsPrincipal principal,
            ISubscriptionBillingService service,
            CancellationToken cancellationToken) =>
                await HandleAsync(new SubscribeEndpointRequest(principal.Identity?.Name, request.ProductHandle, cancellationToken), service))
            .RequireAuthorization("MaxioJwt")
            .Produces<SubscriptionView>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeEndpointRequest request, ISubscriptionBillingService service)
    {
        if (string.IsNullOrWhiteSpace(request.UserName) || string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "A valid productHandle is required.");
        }

        try
        {
            var subscription = await service.SubscribeAsync(request.UserName, request.ProductHandle, request.CancellationToken);
            return Results.Ok(subscription);
        }
        catch (System.Exception exception) when (SubscriptionEndpointErrors.IsHandled(exception))
        {
            return SubscriptionEndpointErrors.ToResult(exception);
        }
    }
}

public sealed record SubscribeEndpointRequest(string? UserName, string? ProductHandle, CancellationToken CancellationToken);
