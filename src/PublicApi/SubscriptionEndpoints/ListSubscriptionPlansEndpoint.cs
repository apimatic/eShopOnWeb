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

/// <summary>
/// Lists the subscription plans on offer (the products of the configured Maxio product family)
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, MaxioSubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioSubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioSubscriptionService service, CancellationToken ct)
    {
        var response = new ListSubscriptionPlansResponse();
        var list = await service.ListPlansAsync(ct);
        response.Plans.AddRange(list.Plans);
        response.IsTruncated = list.IsTruncated;
        return Results.Ok(response);
    }
}
