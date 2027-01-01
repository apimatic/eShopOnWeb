using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans on offer
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionService service, CancellationToken ct)
    {
        var plans = await service.ListPlansAsync(ct);
        return Results.Ok(new SubscriptionPlansResponse { Plans = plans.Plans, Truncated = plans.Truncated });
    }
}

public class SubscriptionPlansResponse : BaseResponse
{
    public System.Collections.Generic.IReadOnlyList<PlanDto> Plans { get; set; } = System.Array.Empty<PlanDto>();
    /// <summary>True when the page cap cut the list short.</summary>
    public bool Truncated { get; set; }
}
