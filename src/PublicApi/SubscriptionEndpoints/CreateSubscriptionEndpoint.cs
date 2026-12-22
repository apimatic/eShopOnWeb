using System;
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
/// Subscribes the authenticated shopper to a plan. Ensures a Maxio customer exists
/// for the shopper and enrolls them in the requested plan; idempotent — subscribing
/// twice returns the existing subscription instead of creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager, IMaxioBillingService billingService) =>
            {
                // Server-assigned from the JWT; the request body can never set it.
                request.Shopper = await CurrentShopper.ResolveAsync(user, userManager);
                return await HandleAsync(request, billingService);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioBillingService billingService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (request.Shopper is null)
        {
            return MaxioErrorResults.ShopperNotFound();
        }

        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return MaxioErrorResults.BadRequest(
                "A product handle (plan) is required. See GET /api/subscription-plans for the available plans.");
        }

        try
        {
            var outcome = await billingService.SubscribeAsync(
                request.Shopper.Id,
                request.Shopper.UserName,
                request.Shopper.Email,
                request.ProductHandle.Trim());

            response.Subscription = SubscriptionDto.FromSubscription(outcome.Subscription);
            response.Created = outcome.Created;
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