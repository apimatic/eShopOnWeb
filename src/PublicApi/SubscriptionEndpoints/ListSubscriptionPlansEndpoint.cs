using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (
                ISubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                return await HandleAsync(billingService, cancellationToken);
            })
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .WithTags("SubscriptionEndpoints")
            .Produces<ListSubscriptionPlansResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway);
    }

    public Task<IResult> HandleAsync(ISubscriptionBillingService billingService)
    {
        return HandleAsync(billingService, CancellationToken.None);
    }

    private static async Task<IResult> HandleAsync(
        ISubscriptionBillingService billingService,
        CancellationToken cancellationToken)
    {
        var plans = await billingService.GetPlansAsync(cancellationToken);
        return Results.Ok(new ListSubscriptionPlansResponse(plans.Select(plan => new SubscriptionPlanDto(
            plan.Handle,
            plan.Name,
            plan.PriceInCents,
            plan.Currency,
            plan.Interval,
            plan.IntervalUnit)).ToArray()));
    }
}

public sealed record ListSubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);
