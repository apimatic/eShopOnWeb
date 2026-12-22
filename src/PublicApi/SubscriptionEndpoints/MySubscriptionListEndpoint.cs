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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists all subscriptions that belong to the authenticated user's Maxio customer.
/// Returns an empty list when the user has never subscribed.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MaxioCustomerInfo, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioBillingService maxioBillingService,
                   UserManager<ApplicationUser> userManager,
                   ClaimsPrincipal user) =>
            {
                // The caller's identity comes from the JWT; resolve it to the Maxio customer
                // identity before handing off to the billing service.
                var customerInfo = await MaxioUserResolver.ResolveAsync(userManager, user);
                return await HandleAsync(customerInfo, maxioBillingService);
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        MaxioCustomerInfo customerInfo,
        IMaxioBillingService maxioBillingService)
    {
        var response = new ListMySubscriptionsResponse(Guid.NewGuid());

        var subscriptions = await maxioBillingService.GetCustomerSubscriptionsAsync(customerInfo);

        response.Subscriptions.AddRange(subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(SubscriptionDtoMapper.Map));

        return Results.Ok(response);
    }
}