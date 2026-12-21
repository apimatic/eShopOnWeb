using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the JWT-authenticated shopper to a plan from the configured product family.
/// </summary>
public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    private readonly IHttpContextAccessor _accessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public CreateSubscriptionEndpoint(IHttpContextAccessor accessor, UserManager<ApplicationUser> userManager)
    {
        _accessor = accessor;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ISubscriptionService subscriptionService) =>
                await HandleAsync(request, subscriptionService))
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService)
    {
        var httpContext = _accessor.HttpContext!;
        var identity = await ResolveSubscriberAsync(httpContext);
        if (identity is null)
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return Results.BadRequest(new { error = "PlanHandle is required." });

        var subscription = await subscriptionService.SubscribeAsync(
            request.CorrelationId(), identity, request.PlanHandle!, httpContext.RequestAborted);
        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = new SubscriptionDto(
                subscription.Id, subscription.PlanHandle, subscription.PlanName,
                subscription.PriceInCents, subscription.Price, subscription.State,
                subscription.NextBillingAt, subscription.Reference)
        };
        return Results.Created("api/my-subscriptions", response);
    }

    private async Task<SubscriberIdentity?> ResolveSubscriberAsync(HttpContext httpContext)
    {
        var reference = httpContext.User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(reference))
            return null;

        var user = await _userManager.FindByNameAsync(reference);
        var email = string.IsNullOrWhiteSpace(user?.Email) ? reference : user.Email;
        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart[..Math.Min(localPart.Length, 50)];
        return new SubscriberIdentity(reference, email, firstName, "Customer");
    }
}
