using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the active subscription plans from the configured Maxio product family.</summary>
public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult>
{
    private readonly ISubscriptionBillingService _billingService;

    public SubscriptionPlansEndpoint(ISubscriptionBillingService billingService) => _billingService = billingService;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (CancellationToken cancellationToken) =>
                await HandleAsync(cancellationToken))
            .RequireAuthorization()
            .Produces<IReadOnlyList<SubscriptionPlanDto>>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync() => HandleAsync(CancellationToken.None);

    public async Task<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var plans = await _billingService.ListPlansAsync(cancellationToken);
        return Results.Ok(plans);
    }
}
