using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Lists the recurring plans available to a logged-in shopper.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionPlanListRequest>
{
    private readonly ISubscriptionBillingService _billing;

    public SubscriptionPlanListEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new SubscriptionPlanListRequest(cancellationToken));
            })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlanListRequest request)
    {
        var response = new SubscriptionPlanListResponse(request.CorrelationId());
        try
        {
            var plans = await _billing.GetPlansAsync(request.CancellationToken);
            response.Plans.AddRange(plans.Select(plan => new SubscriptionPlanDto
            {
                Handle = plan.Handle,
                Name = plan.Name,
                Description = plan.Description,
                PriceInCents = plan.PriceInCents,
                Price = plan.PriceInCents / 100m,
                Interval = plan.Interval,
                IntervalUnit = plan.IntervalUnit,
                PricePointId = plan.PricePointId,
                PricePointHandle = plan.PricePointHandle,
                RequiresPaymentMethod = plan.RequiresPaymentMethod
            }));
            return Results.Ok(response);
        }
        catch (Exception ex)
        {
            return SubscriptionErrorResult.From(ex);
        }
    }
}

public class SubscriptionPlanListRequest : BaseRequest
{
    public CancellationToken CancellationToken { get; }

    public SubscriptionPlanListRequest(CancellationToken cancellationToken = default)
    {
        CancellationToken = cancellationToken;
    }
}
