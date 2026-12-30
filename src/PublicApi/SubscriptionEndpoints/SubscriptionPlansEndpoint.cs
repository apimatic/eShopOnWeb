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
/// Lists the subscription plans on offer (from Maxio, for the configured product family)
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionFacade, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionFacade facade, CancellationToken ct) => await HandleAsync(facade, ct))
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionFacade facade, CancellationToken ct) =>
        facade.PlansAsync(list => Results.Ok(new SubscriptionPlansResponse { Plans = list.Plans, Truncated = list.Truncated }), ct);
}

public class SubscriptionPlansResponse : BaseResponse
{
    public System.Collections.Generic.List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}
