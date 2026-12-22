using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan, with Maxio (Advanced Billing) as the billing
/// system of record. Ensures a Maxio customer exists for the user (keyed by the eShopOnWeb
/// user id, which Maxio enforces uniqueness on) and enrolls them in the plan.
///
/// The operation is idempotent: subscribing twice to the same plan returns the existing
/// subscription (200 OK) instead of creating a duplicate (201 Created only for new sign-ups).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, ClaimsPrincipal, CreateSubscriptionRequest>
{
    private readonly IMaxioBillingService _billingService;
    private readonly UserManager<ApplicationUser> _userManager;

    public CreateSubscriptionEndpoint(IMaxioBillingService billingService, UserManager<ApplicationUser> userManager)
    {
        _billingService = billingService;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (HttpContext httpContext, CreateSubscriptionRequest request) =>
            {
                return await HandleAsync(httpContext.User, request);
            })
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal principal, CreateSubscriptionRequest request)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var user = await CurrentUserResolver.TryResolveAsync(_userManager, principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "planHandle is required. Use GET /api/subscription-plans to list available plans."
            });
        }

        var result = await _billingService.SubscribeAsync(new MaxioSubscribeRequest(
            CustomerReference: user.UserId,
            Email: user.Email,
            FirstName: user.FirstName,
            LastName: user.LastName,
            PlanHandle: request.PlanHandle));

        var subscription = SubscriptionDto.FromModel(result.Subscription);
        response.Subscription = subscription;

        return result.Created
            ? Results.Created($"api/subscriptions/{subscription.Id}", response)
            : Results.Ok(response);
    }
}