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
/// Subscribes the calling shopper to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscriptionRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeBody body, ClaimsPrincipal user, MaxioSubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionRequest
                {
                    UserName = SubscriptionResults.UserName(user),
                    PlanHandle = body.PlanHandle,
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
                Subscription = await service.SubscribeAsync(request.UserName!, request.PlanHandle!, request.Ct)
            }));
}
