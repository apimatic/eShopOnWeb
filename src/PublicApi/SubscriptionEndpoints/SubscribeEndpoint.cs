using System;
using System.Linq;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan (the hero "Subscribe" flow).
/// Ensures a Maxio customer exists for the user, enrolls them in the requested plan,
/// and confirms plan, price, state and next billing date back to the caller.
/// The operation is idempotent: a repeated call for the same user and plan returns the
/// existing subscription (HTTP 200) instead of creating a second one (HTTP 201).
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscribeEndpoint> _logger;

    public SubscribeEndpoint(
        IHttpContextAccessor httpContextAccessor,
        UserManager<ApplicationUser> userManager,
        ILogger<SubscribeEndpoint> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(request, subscriptionBillingService);
            })
           .RequireAuthorization()
           .Produces<SubscribeResponse>(StatusCodes.Status201Created)
           .Produces<SubscribeResponse>(StatusCodes.Status200OK)
           .Produces(StatusCodes.Status401Unauthorized)
           .Produces(StatusCodes.Status404NotFound)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        var user = await ResolveUserAsync();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var signup = new SubscriptionSignup(
            UserId: user.Id,
            UserName: user.UserName ?? string.Empty,
            Email: string.IsNullOrWhiteSpace(user.Email) ? (user.UserName ?? string.Empty) : user.Email,
            ProductHandle: request.ProductHandle,
            FirstName: request.FirstName,
            LastName: request.LastName);

        try
        {
            var result = await subscriptionBillingService.SubscribeAsync(signup);

            var response = new SubscribeResponse
            {
                Subscription = Map(result.Subscription)
            };

            // 201 when a new subscription was created, 200 when an existing one was
            // returned (idempotent replay, e.g. a double-clicked Subscribe button).
            return result.Created
                ? Results.Created($"api/subscriptions/{result.Subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (UnknownSubscriptionPlanException ex)
        {
            return Results.Json(
                new ErrorDetails { StatusCode = StatusCodes.Status404NotFound, Message = ex.Message },
                statusCode: StatusCodes.Status404NotFound);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogError(ex, "Maxio API failure while subscribing user {UserId} to plan {PlanHandle}.", user.Id, request.ProductHandle);
            var detail = ex.Errors.Count > 0 ? $"{ex.Message} Maxio errors: {string.Join("; ", ex.Errors)}" : ex.Message;
            return Results.Json(
                new ErrorDetails { StatusCode = StatusCodes.Status502BadGateway, Message = detail },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// Resolves the Identity user behind the JWT (the token carries the user name).
    /// Returns <c>null</c> when the token does not map to a known account.
    /// </summary>
    private async Task<ApplicationUser?> ResolveUserAsync()
    {
        var userName = _httpContextAccessor.HttpContext?.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        return await _userManager.FindByNameAsync(userName);
    }

    internal static SubscriptionDto Map(Subscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Interval = subscription.Interval,
        IntervalUnit = subscription.IntervalUnit,
        ActivatedAt = subscription.ActivatedAt,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        NextBillingAt = subscription.NextBillingAt,
        CreatedAt = subscription.CreatedAt,
        ExpiresAt = subscription.ExpiresAt,
        CanceledAt = subscription.CanceledAt
    };
}