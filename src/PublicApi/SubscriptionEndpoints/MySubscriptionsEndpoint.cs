using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Returns the authenticated user's subscriptions with live Maxio state.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsEndpoint.EndpointContext>
{
    public sealed record EndpointContext(ApplicationUser User, ISubscriptionService Service);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext httpContext, UserManager<ApplicationUser> userManager,
                ISubscriptionService subscriptionService) =>
            {
                // eShopOnWeb tokens carry the username (ClaimTypes.Name), not a nameid claim.
                var userName = httpContext.User.Identity?.Name;
                var user = string.IsNullOrWhiteSpace(userName)
                    ? null
                    : await userManager.FindByNameAsync(userName);
                if (user is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new EndpointContext(user, subscriptionService));
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithSummary("Lists the current user's subscriptions");
    }

    public async Task<IResult> HandleAsync(EndpointContext context)
    {
        try
        {
            var subscriptions = await context.Service.GetSubscriptionsAsync(context.User.Id);
            var response = new ListMySubscriptionsResponse
            {
                Subscriptions = subscriptions.Select(SubscriptionDto.FromModel).ToList()
            };

            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionPlanListEndpoint.UpstreamError(ex);
        }
    }
}
