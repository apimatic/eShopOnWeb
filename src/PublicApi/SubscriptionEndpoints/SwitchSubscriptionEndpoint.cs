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

/// <summary>Move one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await SubscriptionEndpointSupport.Run(() => service.SwitchAsync(SubscriptionEndpointSupport.UserName(user)!, subscriptionId, request.PlanHandle ?? "", ct)))
           .Produces<SubscriptionDto>()
           .WithTags(SubscriptionEndpointSupport.Tag);
    }

}