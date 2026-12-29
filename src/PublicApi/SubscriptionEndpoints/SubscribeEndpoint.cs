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
/// Subscribe the caller to a plan (idempotent)
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscriptionCall, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleBody body, SubscriptionService service, System.Security.Claims.ClaimsPrincipal user, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionCall(SubscriptionCall.UserOf(user), 0, body.PlanHandle, http.RequestAborted), service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCall call, SubscriptionService service)
    {
        try
        {
            var sub = await service.SubscribeAsync(call.UserName, call.PlanHandle, call.Ct);
            return Results.Ok(SubscriptionResponse.From(sub));
        }
        catch (MaxioServiceException ex)
        {
            return SubscriptionResults.Failure(ex);
        }
    }
}
