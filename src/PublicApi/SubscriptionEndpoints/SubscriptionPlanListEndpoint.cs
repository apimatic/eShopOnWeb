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
    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public System.Collections.Generic.IReadOnlyList<SubscriptionPlanDto> Plans { get; set; } = System.Array.Empty<SubscriptionPlanDto>();
    /// <summary>True when the plan list hit the safety cap and may be incomplete.</summary>
    public bool Truncated { get; set; }
}

/// <summary>
/// Lists the subscription plans offered by the billing system
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IMaxioSubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(service, http.RequestAborted);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(IMaxioSubscriptionService service) => HandleAsync(service, CancellationToken.None);

    private async Task<IResult> HandleAsync(IMaxioSubscriptionService service, CancellationToken ct)
    {
        var result = await service.ListPlansAsync(ct);
        return Results.Ok(new ListSubscriptionPlansResponse(System.Guid.Empty)
        {
            Plans = result.Plans,
            Truncated = result.Truncated
        });
    }
}
