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

/// <summary>Lists the current shopper's subscriptions as reported by Maxio.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MySubscriptionListRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal principal, UserManager<ApplicationUser> userManager, ISubscriptionService subscriptions) =>
            {
                IResult result;
                var identity = await SubscriptionIdentity.ResolveAsync(principal, userManager);
                if (identity is null)
                {
                    result = Results.Unauthorized();
                }
                else
                {
                    try
                    {
                        result = await HandleAsync(
                            new MySubscriptionListRequest(identity.Id), subscriptions);
                    }
                    catch (Exception ex)
                    {
                        result = SubscriptionEndpointErrors.Map(ex);
                    }
                }

                return result;
            })
            .Produces<MySubscriptionListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionListRequest request, ISubscriptionService subscriptions)
    {
        var subscriptionsForUser = await subscriptions.GetMySubscriptionsAsync(request.UserId);
        var response = new MySubscriptionListResponse(request.CorrelationId());
        response.Subscriptions.AddRange(subscriptionsForUser);
        return Results.Ok(response);
    }
}
