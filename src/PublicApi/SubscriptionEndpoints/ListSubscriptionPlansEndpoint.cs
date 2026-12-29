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
/// List the plans available for subscription
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionCall, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            ( SubscriptionService service, System.Security.Claims.ClaimsPrincipal user, HttpContext http) =>
            {
                return await HandleAsync(new SubscriptionCall(SubscriptionCall.UserOf(user), 0, null, http.RequestAborted), service);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCall call, SubscriptionService service)
    {
        try
        {
            var catalog = await service.GetPlansAsync(call.Ct);
            return Results.Ok(new ListSubscriptionPlansResponse { Plans = catalog.Plans.ToList(), IsComplete = catalog.IsComplete });
        }
        catch (MaxioServiceException ex)
        {
            return SubscriptionResults.Failure(ex);
        }
    }
}
