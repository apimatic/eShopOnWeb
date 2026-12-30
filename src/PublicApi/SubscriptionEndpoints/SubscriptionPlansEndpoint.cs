using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansEndpointRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (
                int? page,
                HttpContext context,
                ISubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                return await HandleAsync(new SubscriptionPlansEndpointRequest(page ?? 1, userId, cancellationToken), billingService);
            })
            .RequireAuthorization()
            .Produces<SubscriptionPlansResponse>()
            .ProducesProblem(400)
            .ProducesProblem(502)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlansEndpointRequest request, ISubscriptionBillingService billingService)
    {
        if (request.UserId is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await billingService.ListPlansAsync(request.Page, request.CancellationToken));
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.FromException(exception);
        }
    }
}

public sealed record SubscriptionPlansEndpointRequest(int Page, string? UserId, CancellationToken CancellationToken);
