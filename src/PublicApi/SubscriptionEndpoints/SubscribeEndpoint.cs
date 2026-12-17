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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a Maxio subscription plan.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest>
{
    private readonly ISubscriptionService _subscriptionService;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(
        ISubscriptionService subscriptionService,
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor)
    {
        _subscriptionService = subscriptionService;
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, CancellationToken cancellationToken) =>
            {
                return await HandleCoreAsync(request, cancellationToken);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request)
    {
        return HandleCoreAsync(request, CancellationToken.None);
    }

    private async Task<IResult> HandleCoreAsync(SubscribeRequest request, CancellationToken cancellationToken)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var user = httpContext is null
            ? null
            : await SubscriptionEndpointUser.GetCurrentUserAsync(httpContext, _userManager);

        if (user is null)
        {
            return Results.Unauthorized();
        }

        var planHandle = FirstNonEmpty(request.PlanHandle, request.ProductHandle, request.Handle);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return Results.BadRequest(new { error = "planHandle is required." });
        }

        var result = await _subscriptionService.SubscribeAsync(
            user.Id,
            user.Email ?? string.Empty,
            user.UserName ?? string.Empty,
            planHandle,
            cancellationToken);

        var subscription = result.Subscription;
        var response = new SubscribeResponse
        {
            SubscriptionId = subscription.Id,
            Reference = subscription.Reference,
            CustomerId = subscription.CustomerId,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            State = subscription.State,
            NextBillingDate = subscription.NextBillingDate,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CreatedAt = subscription.CreatedAt,
            AlreadyExisted = result.AlreadyExisted
        };

        return result.AlreadyExisted
            ? Results.Ok(response)
            : Results.Created("api/my-subscriptions", response);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}
