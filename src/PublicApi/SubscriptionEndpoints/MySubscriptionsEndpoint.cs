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
/// Lists the calling shopper's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, MaxioSubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionRequest { UserName = SubscriptionResults.UserName(user), Ct = http.RequestAborted }, service);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, MaxioSubscriptionService service) =>
        SubscriptionResults.Handle(async () =>
            Results.Ok(new MySubscriptionsResponse(request.CorrelationId())
            {
                Subscriptions = await service.ListMySubscriptionsAsync(request.UserName!, request.Ct)
            }));
}
