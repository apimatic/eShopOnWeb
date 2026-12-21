using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the plans in the configured Maxio product family.
/// </summary>
public sealed class SubscriptionPlansListEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    private readonly IHttpContextAccessor _accessor;

    public SubscriptionPlansListEndpoint(IHttpContextAccessor accessor)
    {
        _accessor = accessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService) => await HandleAsync(subscriptionService))
            .Produces<SubscriptionPlansListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService)
    {
        var correlationId = Guid.NewGuid();
        var plans = await subscriptionService.GetPlansAsync(correlationId, _accessor.HttpContext!.RequestAborted);
        var response = new SubscriptionPlansListResponse(correlationId)
        {
            Plans = plans.Plans.Select(p => new SubscriptionPlanDto(
                p.Handle, p.Name, p.PriceInCents, (p.PriceInCents ?? 0) / 100m,
                p.BillingInterval, p.PricePointId, p.RequiresPaymentMethod)).ToList(),
            Truncated = plans.Truncated
        };
        return Results.Ok(response);
    }
}
