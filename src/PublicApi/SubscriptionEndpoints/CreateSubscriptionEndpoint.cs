using System;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Ensures a Maxio customer exists for the authenticated user and subscribes them to a plan.
/// </summary>
public class CreateSubscriptionEndpoint
    : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService, ClaimsPrincipal>
{
    private readonly UserManager<ApplicationUser> _userManager;

    public CreateSubscriptionEndpoint(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionBillingService service) =>
            {
                return await HandleAsync(request, service, user);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService service,
        ClaimsPrincipal user)
    {
        var userId = user.GetUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            return SubscriptionEndpointResults.Error(
                401,
                "The authenticated user identity was not present in the token.");
        }

        var planHandle = request.ResolvePlanHandle();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return SubscriptionEndpointResults.Error(
                400,
                "A planHandle is required in the request body.");
        }

        var appUser = await _userManager.FindByNameAsync(userId);
        var email = appUser?.Email ?? userId;

        try
        {
            var result = await service.SubscribeAsync(userId, email, planHandle);
            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = SubscriptionDto.From(result.Subscription),
                Created = result.Created
            };

            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (Exception ex) when (
            ex is SubscriptionPlanNotFoundException
            or MaxioApiException
            or HttpRequestException
            or TaskCanceledException)
        {
            return SubscriptionEndpointResults.FromException(ex);
        }
    }
}
