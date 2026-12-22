using System;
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
/// Subscribes the authenticated user to a plan. Ensures a Maxio customer exists for the
/// user (idempotently), enrolls them in the plan, and returns the subscription with its
/// plan, price, state and next billing date.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioBillingService, MaxioCustomerInfo>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request,
                   IMaxioBillingService maxioBillingService,
                   UserManager<ApplicationUser> userManager,
                   ClaimsPrincipal user) =>
            {
                // The caller's identity comes from the JWT; resolve it to the Maxio customer
                // identity before handing off to the billing service.
                var customerInfo = await MaxioUserResolver.ResolveAsync(userManager, user);
                return await HandleAsync(request, maxioBillingService, customerInfo);
            })
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        IMaxioBillingService maxioBillingService,
        MaxioCustomerInfo customerInfo)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var enrollment = await maxioBillingService.SubscribeAsync(customerInfo, request.ProductHandle ?? string.Empty);

        response.Subscription = SubscriptionDtoMapper.Map(enrollment.Subscription);
        response.AlreadyExisted = enrollment.AlreadyExisted;

        return Results.Ok(response);
    }
}