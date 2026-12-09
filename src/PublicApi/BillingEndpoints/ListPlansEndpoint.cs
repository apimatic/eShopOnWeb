using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record ListPlansResponse(System.Collections.Generic.IReadOnlyList<PlanDto> Plans, bool Truncated);

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (MaxioBillingService billing, CancellationToken ct) =>
            {
                var (plans, truncated) = await billing.ListPlansAsync(ct);
                return Results.Ok(new ListPlansResponse(plans, truncated));
            })
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}
