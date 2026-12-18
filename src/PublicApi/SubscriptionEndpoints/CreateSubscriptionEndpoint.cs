using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated user to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest>
{
    private readonly ISubscriptionBillingService _billingService;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(
        ISubscriptionBillingService billingService,
        UserManager<ApplicationUser> userManager,
        ILogger<CreateSubscriptionEndpoint> logger)
    {
        _billingService = billingService;
        _userManager = userManager;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, HttpContext httpContext) =>
            {
                request.User = user;
                request.CancellationToken = httpContext.RequestAborted;
                return await HandleAsync(request);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request)
    {
        var username = SubscriptionIdentity.GetUserName(request.User);
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        var planHandle = new[] { request.PlanHandle, request.ProductHandle, request.Handle }
            .FirstOrDefault(h => !string.IsNullOrWhiteSpace(h))
            ?.Trim();

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return SubscriptionEndpointResults.Error(400, "A planHandle is required.");
        }

        try
        {
            var profile = await SubscriptionIdentity.BuildProfileAsync(username, _userManager);
            var result = await _billingService.SubscribeAsync(
                profile.Reference,
                profile.Email,
                profile.FirstName,
                profile.LastName,
                planHandle,
                request.CancellationToken);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = MapSubscription(result.Subscription),
                Created = result.Created
            };

            return result.Created
                ? Results.Created($"api/subscriptions/{result.Subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (Exception ex)
        {
            if (SubscriptionEndpointResults.TryMap(ex, _logger, out var result))
            {
                return result;
            }

            throw;
        }
    }

    private static SubscriptionDto MapSubscription(ApplicationCore.SubscriptionBilling.SubscriptionInfo subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            ProductId = subscription.ProductId,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            State = subscription.State,
            NextBillingDate = subscription.NextBillingDate,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            ExpiresAt = subscription.ExpiresAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
            CustomerId = subscription.CustomerId,
            CustomerReference = subscription.CustomerReference
        };
    }
}
