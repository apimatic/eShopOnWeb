using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the calling shopper's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioSubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionRequest
                {
                    UserName = SubscriptionResults.UserName(user),
                    SubscriptionId = subscriptionId,
                    Ct = http.RequestAborted
                }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, MaxioSubscriptionService service) =>
        SubscriptionResults.Handle(async () =>
            Results.Ok(new SubscriptionResponse(request.CorrelationId())
            {
                Subscription = await service.CancelAsync(request.UserName!, request.SubscriptionId, request.Ct)
            }));
}
