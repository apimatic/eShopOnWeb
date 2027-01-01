using System;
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

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListPlansResponse() { }
    public System.Collections.Generic.List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
    public int? NextPage { get; set; }
}

/// <summary>Lists the plans this shop offers (from the configured Maxio product family)</summary>
public class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct)
    {
        var result = await service.ListPlansAsync(ct);
        return Results.Ok(new ListPlansResponse(Guid.NewGuid())
        {
            Plans = result.Items, Truncated = result.Truncated, NextPage = result.NextPage
        });
    }
}
