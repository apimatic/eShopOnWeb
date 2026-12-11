using System.Threading;
using System.Threading.Tasks;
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
    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public ListSubscriptionPlansResponse()
    {
    }

    public System.Collections.Generic.List<PlanDto> Plans { get; set; } = new();

    /// <summary>True when the plan list may be incomplete (page ceiling reached).</summary>
    public bool Truncated { get; set; }
}

/// <summary>
/// List the subscription plans available in the configured Maxio product family
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBilling billing, CancellationToken ct) =>
            {
                return await HandleAsync(billing, ct);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionBilling billing) => HandleAsync(billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(ISubscriptionBilling billing, CancellationToken ct)
    {
        var plans = await billing.ListPlansAsync(ct);
        var response = new ListSubscriptionPlansResponse { Truncated = plans.Truncated };
        response.Plans.AddRange(plans.Plans);
        return Results.Ok(response);
    }
}
