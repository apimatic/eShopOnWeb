using System;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.PlanEndpoints;

/// <summary>
/// Lists the plans a shopper can subscribe to
/// </summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService billing, CancellationToken ct) =>
            {
                return await HandleAsync(billing, ct);
            })
            .Produces<ListPlansResponse>()
            .WithTags("PlanEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioBillingService billing, CancellationToken ct)
    {
        var list = await billing.ListPlansAsync(ct);
        return Results.Ok(new ListPlansResponse { Plans = list.Plans, Truncated = list.Truncated });
    }
}

public class ListPlansResponse : BaseResponse
{
    public System.Collections.Generic.IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();

    /// <summary>True when the plan walk was cut short by its page cap.</summary>
    public bool Truncated { get; set; }
}
