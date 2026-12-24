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
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a recurring plan. The Maxio customer
/// and subscription are created idempotently, so retries and double-clicks do
/// not create duplicates.
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    private readonly ISubscriptionBillingService _billingService;

    public SubscribeEndpoint(ISubscriptionBillingService billingService)
    {
        _billingService = billingService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async Task<IResult> (SubscribeRequest? request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager) =>
            {
                var subscriber = await SubscriberIdentityResolver.ResolveAsync(user, userManager);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                var result = await _billingService.SubscribeAsync(subscriber, request?.PlanHandle);
                var response = new SubscribeResponse(request?.CorrelationId() ?? Guid.NewGuid())
                {
                    Subscription = SubscriptionDto.FromModel(result.Subscription),
                    CustomerCreated = result.CustomerCreated,
                    AlreadyExisted = result.AlreadyExisted
                };

                if (result.AlreadyExisted)
                {
                    return Results.Ok(response);
                }

                return Results.Created($"api/subscriptions/{response.Subscription.Id}", response);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }
}