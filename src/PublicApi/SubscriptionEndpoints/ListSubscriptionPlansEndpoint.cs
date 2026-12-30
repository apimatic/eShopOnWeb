using System.Security.Claims;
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

/// <summary>List the plans offered by the configured Maxio product family</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
           .Produces<ListResult<SubscriptionPlanDto>>()
           .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointSupport.Run(() => service.ListPlansAsync(ct));
}
