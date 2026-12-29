using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the caller's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionCall, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            ( SubscriptionService service, System.Security.Claims.ClaimsPrincipal user, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionCall(SubscriptionCall.UserOf(user), 0, null, http.RequestAborted), service);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCall call, SubscriptionService service)
    {
        try
        {
            var subs = await service.GetMySubscriptionsAsync(call.UserName, call.Ct);
            return Results.Ok(new ListMySubscriptionsResponse { Subscriptions = subs.ToList() });
        }
        catch (MaxioServiceException ex)
        {
            return SubscriptionResults.Failure(ex);
        }
    }
}
