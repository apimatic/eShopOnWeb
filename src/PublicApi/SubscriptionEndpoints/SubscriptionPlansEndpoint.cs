using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<PlanItem> Plans { get; set; } = new();
    /// <summary>True when the plan catalog was cut short by the page cap.</summary>
    public bool IsPartial { get; set; }
}

/// <summary>
/// Lists the subscription plans the shop offers (products of the configured Maxio product family)
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
            await SubscriptionEndpointSupport.ExecuteAsync(async () =>
            {
                var list = await service.ListPlansAsync(ct);
                return Results.Ok(new ListSubscriptionPlansResponse
                {
                    IsPartial = list.IsPartial,
                    Plans = list.Plans.Select(p => new PlanItem
                    {
                        Handle = p.Handle, Name = p.Name, Description = p.Description, PriceInCents = p.PriceInCents,
                        Price = p.Price, Interval = p.Interval, IntervalUnit = p.IntervalUnit
                    }).ToList()
                });
            }))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
