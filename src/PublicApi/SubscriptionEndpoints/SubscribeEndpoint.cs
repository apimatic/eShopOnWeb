using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Ensures a Maxio customer exists for the
/// user (idempotent) and enrolls them in the plan; repeating the request for the same
/// user and plan returns the existing active subscription instead of creating a duplicate.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ClaimsPrincipal>
{
    private readonly ISubscriptionManager _subscriptionManager;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscribeEndpoint(ISubscriptionManager subscriptionManager, UserManager<ApplicationUser> userManager)
    {
        _subscriptionManager = subscriptionManager;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ClaimsPrincipal user) =>
            {
                return await HandleAsync(request, user);
            })
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
           .Produces(StatusCodes.Status400BadRequest)
           .Produces(StatusCodes.Status404NotFound)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var account = await SubscriptionMappings.ResolveUserAsync(_userManager, user);
        if (account is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "planHandle is required.",
            });
        }

        var outcome = await _subscriptionManager.SubscribeAsync(account, request.PlanHandle);

        response.Subscription = SubscriptionMappings.ToDto(outcome.Subscription);
        response.MaxioCustomerId = outcome.MaxioCustomerId;
        response.Created = outcome.Created;

        return outcome.Created
            ? Results.Created($"api/subscriptions/{outcome.Subscription.Id}", response)
            : Results.Ok(response);
    }
}