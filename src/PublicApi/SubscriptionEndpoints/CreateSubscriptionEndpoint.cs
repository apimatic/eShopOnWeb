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
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Ensures a Maxio customer exists for the
/// eShopOnWeb user (idempotent, keyed on the user id) and enrolls them in the plan.
/// Re-submitting the same request returns the already-ongoing subscription instead of
/// creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IAppLogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(UserManager<ApplicationUser> userManager, IAppLogger<CreateSubscriptionEndpoint> logger)
    {
        _userManager = userManager;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreateSubscriptionRequest request, ClaimsPrincipal user, IMaxioBillingService billingService) =>
            {
                // The caller's identity comes from the verified JWT; never trust a client-supplied value.
                request.Username = user.Identity?.Name;
                return await HandleAsync(request, billingService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioBillingService billingService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.Username))
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle) && request.PlanId is null)
        {
            return Results.BadRequest(new { errors = new[] { "Either planHandle or planId must be provided." } });
        }

        var applicationUser = await _userManager.FindByNameAsync(request.Username);
        if (applicationUser is null)
        {
            // Token is valid but the user no longer exists (e.g. database was re-seeded).
            return Results.Unauthorized();
        }

        var subscriber = new MaxioSubscriber(applicationUser.Id, applicationUser.Email ?? applicationUser.UserName ?? request.Username);

        MaxioSubscribeResult? result;
        try
        {
            result = await billingService.SubscribeAsync(subscriber, request.PlanHandle, request.PlanId);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning("Maxio rejected the subscription request for user {Username}: {Message}", request.Username, ex.Message);

            if (ex.StatusCode == 422)
            {
                return Results.BadRequest(new { errors = ex.Errors });
            }

            return Results.Json(
                new { errors = new[] { "The billing system is currently unavailable. Please try again." } },
                statusCode: StatusCodes.Status502BadGateway);
        }

        if (result is null)
        {
            return Results.NotFound(new { message = "Plan not found in the subscription catalog." });
        }

        response.Subscription = result.Subscription.ToDto();

        return result.Created
            ? Results.Created($"api/subscriptions/{result.Subscription.Id}", response)
            : Results.Ok(response);
    }
}