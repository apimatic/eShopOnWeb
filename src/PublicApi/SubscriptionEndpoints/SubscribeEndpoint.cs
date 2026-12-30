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
                HttpContext context,
                ISubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                return await HandleAsync(new SubscribeEndpointRequest(request, userId, cancellationToken), billingService);
            })
            .RequireAuthorization()
            .Produces<SubscriptionActionResponse>()
            .ProducesProblem(400)
            .ProducesProblem(502)
            .ProducesProblem(503)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeEndpointRequest endpointRequest, ISubscriptionBillingService billingService)
    {
        if (endpointRequest.UserId is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(endpointRequest.Request.PlanHandle))
        {
            return Results.BadRequest(new { message = "PlanHandle is required." });
        }

        try
        {
            var response = await billingService.SubscribeAsync(
                endpointRequest.UserId,
                endpointRequest.Request.PlanHandle,
                endpointRequest.CancellationToken);
            return response.Pending
                ? Results.Accepted("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.FromException(exception);
        }
    }
}

public sealed record SubscribeEndpointRequest(SubscribeRequest Request, string? UserId, CancellationToken CancellationToken);
