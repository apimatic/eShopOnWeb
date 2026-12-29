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

/// <summary>Lists the plans (products of the configured Maxio product family) a shopper can subscribe to.</summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, CancellationToken, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ISubscriptionService service) =>
            {
                return await HandleAsync(http.RequestAborted, service);
            })
            .Produces<PlanList>()
            .WithTags(SubscriptionEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(CancellationToken ct, ISubscriptionService service) =>
        SubscriptionEndpointSupport.RunAsync(async () => Results.Ok(await service.GetPlansAsync(ct)));
}
