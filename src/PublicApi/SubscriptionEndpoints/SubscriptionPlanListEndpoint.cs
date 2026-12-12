using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary>False when the plan list was cut short (page cap) — more plans may exist; retry later.</summary>
    public bool IsComplete { get; set; } = true;
}

public record ListSubscriptionPlansQuery(CancellationToken RequestAborted);

/// <summary>
/// Lists the subscription plans offered (the products of the configured Maxio product family).
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ListSubscriptionPlansQuery, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBillingService billing, CancellationToken requestAborted) =>
            {
                return await HandleAsync(new ListSubscriptionPlansQuery(requestAborted), billing);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .Produces<ErrorDetails>(StatusCodes.Status503ServiceUnavailable)
            .Produces<ErrorDetails>(StatusCodes.Status504GatewayTimeout)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansQuery query, ISubscriptionBillingService billing)
    {
        try
        {
            var catalog = await billing.GetPlansAsync(query.RequestAborted);
            var response = new ListSubscriptionPlansResponse
            {
                Plans = catalog.Plans.Select(SubscriptionPlanDto.From).ToList(),
                IsComplete = catalog.IsComplete,
            };
            return Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return BillingResults.From(ex);
        }
    }
}
