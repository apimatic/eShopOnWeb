using System;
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

/// <summary>Cancels one of the caller's subscriptions immediately.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, int, MaxioSubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, MaxioSubscriptionService service, HttpContext http) =>
                await HandleAsync(subscriptionId, service, http))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, MaxioSubscriptionService service, HttpContext http) =>
        SubscriptionResults.RunAsync(async () =>
        {
            var outcome = await service.CancelAsync(http.User.Identity?.Name, subscriptionId, http.RequestAborted);
            return SubscriptionResults.Outcome(new SubscriptionResponse(Guid.NewGuid()), outcome);
        });
}
