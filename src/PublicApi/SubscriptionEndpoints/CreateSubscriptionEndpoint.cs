using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan.
/// The Maxio customer for the eShopOnWeb user is provisioned idempotently
/// (looked up by the user's stable reference before creation), and the
/// enrollment itself is idempotent too: a repeated subscribe for the same plan
/// returns the existing live subscription instead of creating a second one.
/// The caller's identity comes from the JWT.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, MaxioUserProfile, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ClaimsPrincipal principal, IMaxioUserResolver userResolver, IMaxioBillingService billingService) =>
            {
                var user = await userResolver.ResolveAsync(principal);
                if (user is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(request, user, billingService);
            })
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, MaxioUserProfile user, IMaxioBillingService billingService)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "planHandle is required. Use GET /api/subscription-plans to list the available plans.",
            });
        }

        var subscription = await billingService.SubscribeAsync(user, request.PlanHandle.Trim());

        var response = new CreateSubscriptionResponse
        {
            Subscription = SubscriptionDto.FromMaxio(subscription),
        };

        return Results.Ok(response);
    }
}