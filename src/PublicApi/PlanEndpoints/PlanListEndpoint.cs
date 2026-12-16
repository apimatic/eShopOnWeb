using System;
using System.Collections.Generic;
using System.Linq;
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

public sealed class PlanListRequest
{
}

public sealed class PlanListResponse
{
    public IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();

    public bool Truncated { get; set; }
}

/// <summary>
/// Lists the Maxio plans a shopper can subscribe to.
/// </summary>
public class PlanListEndpoint : IEndpoint<IResult, PlanListRequest>
{
    private readonly MaxioBillingService _billing;

    public PlanListEndpoint(MaxioBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            async (CancellationToken cancellationToken) =>
                await HandleAsync(new PlanListRequest(), cancellationToken))
            .Produces<PlanListResponse>()
            .WithTags("PlanEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });
    }

    public Task<IResult> HandleAsync(PlanListRequest request) =>
        HandleAsync(request, CancellationToken.None);

    public async Task<IResult> HandleAsync(PlanListRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var (plans, truncated) = await _billing.ListPlansAsync(cancellationToken);
            return Results.Ok(new PlanListResponse
            {
                Plans = plans.Select(MaxioDtos.ToPlan).ToList(),
                Truncated = truncated
            });
        }
        catch (Exception exception)
        {
            return MaxioResults.FromException(exception);
        }
    }
}
