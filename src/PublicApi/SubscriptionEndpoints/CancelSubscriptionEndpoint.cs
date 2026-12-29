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
/// Cancels one of the caller's subscriptions immediately
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, SubscriptionCall>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionCaller caller, CancellationToken ct) =>
            {
                return await HandleAsync(new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, new SubscriptionCall(user, caller, ct));
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, SubscriptionCall call)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        return await call.Caller.RunAsync("cancel-subscription", request.CorrelationId(), call.User, async u =>
        {
            var sub = await call.Caller.Subscriptions.CancelAsync(u, request.SubscriptionId, call.Ct);
            response.Subscription = SubscriptionDto.From(sub);
            return Results.Ok(response);
        });
    }
}
