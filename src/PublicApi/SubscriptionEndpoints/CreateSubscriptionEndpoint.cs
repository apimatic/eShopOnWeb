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

/// <summary>Subscribes the caller to a plan (idempotent: a repeat returns the existing subscription).</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequestBody, MaxioSubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequestBody body, MaxioSubscriptionService service, HttpContext http) => await HandleAsync(body, service, http))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequestBody body, MaxioSubscriptionService service, HttpContext http) =>
        SubscriptionResults.RunAsync(async () =>
        {
            var outcome = await service.SubscribeAsync(http.User.Identity?.Name, body?.PlanHandle, http.RequestAborted);
            return SubscriptionResults.Outcome(new SubscriptionResponse(Guid.NewGuid()), outcome);
        });
}
