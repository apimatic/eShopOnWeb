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

/// <summary>Lists the subscription plans on offer</summary>
public class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await SubscriptionEndpointSupport.Run(user, _ => HandleAsync(service, ct)))
            .Produces<SubscriptionPlansResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct) =>
        Results.Ok(await service.ListPlansAsync(ct));
}
