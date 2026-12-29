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

/// <summary>
/// Subscribes the caller to a plan (idempotent: repeating it returns the subscription the caller already holds)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionCall>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, SubscriptionCaller caller, CancellationToken ct) =>
            {
                return await HandleAsync(request, new SubscriptionCall(user, caller, ct));
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, SubscriptionCall call)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        return await call.Caller.RunAsync("subscribe", request.CorrelationId(), call.User, async u =>
        {
            var sub = await call.Caller.Subscriptions.SubscribeAsync(u, request.PlanHandle, call.Ct);
            response.Subscription = SubscriptionDto.From(sub);
            return Results.Ok(response);
        });
    }
}
