using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CancellationToken cancellationToken, ISubscriptionBillingService billingService, ILogger<SubscriptionPlansEndpoint> logger) =>
            {
                return await HandleAsync(cancellationToken, billingService, logger);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionBilling");
    }

    private static async Task<IResult> HandleAsync(
        CancellationToken cancellationToken,
        ISubscriptionBillingService billingService,
        ILogger<SubscriptionPlansEndpoint> logger)
    {
        var correlationId = Guid.NewGuid();
        var response = new ListSubscriptionPlansResponse(correlationId);

        try
        {
            var catalog = await billingService.GetPlansAsync(correlationId, cancellationToken);
            response.Truncated = catalog.Truncated;
            response.Plans = catalog.Plans.Select(MapPlan).ToList();
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointHelpers.Error(ex, correlationId, logger);
        }
    }

    private static SubscriptionPlanDto MapPlan(SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            Handle = plan.Handle,
            Name = plan.Name,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            RequireCreditCard = plan.RequireCreditCard
        };
    }
}
