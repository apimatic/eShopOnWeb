using System;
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
/// Lists the available subscription plans: the products of the configured Maxio product family
/// (<c>Maxio:ProductFamilyHandle</c>), each with its subscribable price points.
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionBillingService service) =>
            {
                var username = user.Identity?.Name;
                if (string.IsNullOrEmpty(username) || await userManager.FindByNameAsync(username) is null)
                    return Results.Unauthorized();

                return await HandleAsync(new ListSubscriptionPlansRequest { Username = username }, service);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, ISubscriptionBillingService service)
    {
        var response = new ListSubscriptionPlansResponse(request.CorrelationId());
        try
        {
            var plans = await service.GetAvailablePlansAsync();
            response.Plans = plans.Select(SubscriptionEndpointMappings.ToDto).ToList();
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointMappings.ToProblem("Subscription plans unavailable", ex);
        }
    }
}