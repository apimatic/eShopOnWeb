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
/// Move one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SubscriptionCall, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleBody body, SubscriptionService service, System.Security.Claims.ClaimsPrincipal user, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionCall(SubscriptionCall.UserOf(user), subscriptionId, body.PlanHandle, http.RequestAborted), service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCall call, SubscriptionService service)
    {
        try
        {
            var sub = await service.SwitchAsync(call.UserName, call.SubscriptionId, call.PlanHandle, call.Ct);
            return Results.Ok(SubscriptionResponse.From(sub));
        }
        catch (MaxioServiceException ex)
        {
            return SubscriptionResults.Failure(ex);
        }
    }
}
