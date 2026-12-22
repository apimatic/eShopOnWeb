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
/// Lists the authenticated shopper's subscriptions, as tracked by the billing
/// system of record (Maxio).
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, UserManager<ApplicationUser> userManager, IMaxioBillingService billingService) =>
            {
                var shopper = await CurrentShopper.ResolveAsync(user, userManager);
                if (shopper is null)
                {
                    return MaxioErrorResults.ShopperNotFound();
                }

                var request = new ListMySubscriptionsRequest { Shopper = shopper };
                return await HandleAsync(request, billingService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, IMaxioBillingService billingService)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        if (request.Shopper is null)
        {
            return MaxioErrorResults.ShopperNotFound();
        }

        try
        {
            var subscriptions = await billingService.GetSubscriptionsAsync(request.Shopper.Id);
            response.Subscriptions = subscriptions.Select(SubscriptionDto.FromSubscription).ToList();
        }
        catch (MaxioApiException ex)
        {
            return MaxioErrorResults.FromMaxioApiException(ex);
        }
        catch (MaxioConfigurationException ex)
        {
            return MaxioErrorResults.BillingNotConfigured(ex.Message);
        }

        return Results.Ok(response);
    }
}