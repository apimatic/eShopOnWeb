using System.Collections.Generic;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>False when the plan list was cut short and may be missing plans.</summary>
    public bool IsComplete { get; set; }
}

/// <summary>
/// Lists the subscription plans offered by the configured Maxio product family
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
            {
                var catalog = await service.GetPlansAsync(ct);
                return Results.Ok(new ListSubscriptionPlansResponse(System.Guid.NewGuid())
                {
                    Plans = new List<PlanDto>(catalog.Plans),
                    IsComplete = catalog.IsComplete
                });
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
