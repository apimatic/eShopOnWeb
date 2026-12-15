using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PlanEndpoints;

/// <summary>
/// Lists the plans a shopper can subscribe to.
/// </summary>
public class PlanListEndpoint : IEndpoint<IResult, ListPlansRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            async (MaxioBillingService billing) => await HandleAsync(new ListPlansRequest(), billing))
            .Produces<ListPlansResponse>()
            .WithTags("PlanEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPlansRequest request, MaxioBillingService billing)
    {
        var result = await billing.ListPlansAsync(billing.RequestAborted);
        var response = new ListPlansResponse(request.CorrelationId())
        {
            Truncated = result.Truncated
        };
        response.Plans.AddRange(result.Plans);
        return Results.Ok(response);
    }
}

public class ListPlansRequest : BaseRequest
{
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListPlansResponse()
    {
    }

    public List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}
