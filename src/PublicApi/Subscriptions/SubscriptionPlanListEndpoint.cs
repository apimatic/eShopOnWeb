using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Lists the plans a shopper can subscribe to, read from Maxio's configured product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionPlanListRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal principal, UserManager<ApplicationUser> userManager, ISubscriptionService subscriptions) =>
            {
                IResult result;
                if (await SubscriptionIdentity.ResolveAsync(principal, userManager) is null)
                {
                    result = Results.Unauthorized();
                }
                else
                {
                    try
                    {
                        result = await HandleAsync(new SubscriptionPlanListRequest(), subscriptions);
                    }
                    catch (Exception ex)
                    {
                        result = SubscriptionEndpointErrors.Map(ex);
                    }
                }

                return result;
            })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlanListRequest request, ISubscriptionService subscriptions)
    {
        var plans = await subscriptions.GetPlansAsync();
        var response = new SubscriptionPlanListResponse(request.CorrelationId());
        response.Plans.AddRange(plans);
        return Results.Ok(response);
    }
}
