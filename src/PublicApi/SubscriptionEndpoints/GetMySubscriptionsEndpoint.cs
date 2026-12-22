using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated caller's subscriptions as held by Maxio Advanced Billing (the billing
/// system of record). Empty when the caller has no Maxio customer yet.
/// </summary>
public class GetMySubscriptionsEndpoint : IEndpoint<IResult, GetMySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionBillingService service) =>
            {
                var username = user.Identity?.Name;
                if (string.IsNullOrEmpty(username) || await userManager.FindByNameAsync(username) is null)
                    return Results.Unauthorized();

                return await HandleAsync(new GetMySubscriptionsRequest { Username = username }, service);
            })
            .Produces<GetMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(GetMySubscriptionsRequest request, ISubscriptionBillingService service)
    {
        var response = new GetMySubscriptionsResponse(request.CorrelationId());
        try
        {
            var subscriptions = await service.GetMySubscriptionsAsync(request.Username);
            response.Subscriptions = subscriptions.Select(SubscriptionEndpointMappings.ToDto).ToList();
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointMappings.ToProblem("Subscriptions unavailable", ex);
        }
    }
}