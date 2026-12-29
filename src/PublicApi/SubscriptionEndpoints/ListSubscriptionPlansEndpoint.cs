using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscription plans on offer.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, BaseRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new ListPlansRequest(), service, ct))
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(BaseRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(BaseRequest request, ISubscriptionService service, CancellationToken ct)
    {
        var (plans, truncated) = await service.ListPlansAsync(ct);
        return Results.Ok(new ListPlansResponse(request.CorrelationId()) { Plans = new List<PlanDto>(plans), Truncated = truncated });
    }

    private class ListPlansRequest : BaseRequest { }
}
