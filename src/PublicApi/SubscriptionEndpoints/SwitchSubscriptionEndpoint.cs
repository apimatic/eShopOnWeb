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

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, (int, SwitchRequestBody), MaxioSubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchRequestBody body, MaxioSubscriptionService service, HttpContext http) =>
                await HandleAsync((subscriptionId, body), service, http))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync((int, SwitchRequestBody) request, MaxioSubscriptionService service, HttpContext http) =>
        SubscriptionResults.RunAsync(async () =>
        {
            var outcome = await service.SwitchAsync(http.User.Identity?.Name, request.Item1, request.Item2?.PlanHandle, http.RequestAborted);
            return SubscriptionResults.Outcome(new SubscriptionResponse(Guid.NewGuid()), outcome);
        });
}
