using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans this application offers
/// </summary>
public class SubscriptionPlansListEndpoint : IEndpoint<IResult, CancellationToken, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, ILogger<SubscriptionPlansListEndpoint> logger, CancellationToken ct) =>
            {
                return await SubscriptionEndpointHelper.RunAsync(logger, () => HandleAsync(ct, service));
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancellationToken ct, ISubscriptionService service)
    {
        var (plans, truncated) = await service.ListPlansAsync(ct);
        return Results.Ok(new ListSubscriptionPlansResponse(System.Guid.NewGuid()) { Plans = plans, Truncated = truncated });
    }
}
