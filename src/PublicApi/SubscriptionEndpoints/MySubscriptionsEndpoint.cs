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
/// Lists the Maxio subscriptions belonging to the JWT-authenticated shopper.
/// </summary>
public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    private readonly IHttpContextAccessor _accessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public MySubscriptionsEndpoint(IHttpContextAccessor accessor, UserManager<ApplicationUser> userManager)
    {
        _accessor = accessor;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService) => await HandleAsync(subscriptionService))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService)
    {
        var httpContext = _accessor.HttpContext!;
        var reference = httpContext.User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(reference))
            return Results.Unauthorized();

        var user = await _userManager.FindByNameAsync(reference);
        var email = string.IsNullOrWhiteSpace(user?.Email) ? reference : user.Email;
        var identity = new SubscriberIdentity(reference, email, email.Split('@')[0], "Customer");

        var correlationId = Guid.NewGuid();
        var subscriptions = await subscriptionService.GetMySubscriptionsAsync(
            correlationId, identity, httpContext.RequestAborted);
        var response = new MySubscriptionsResponse(correlationId)
        {
            Subscriptions = subscriptions.Select(s => new SubscriptionDto(
                s.Id, s.PlanHandle, s.PlanName, s.PriceInCents, s.Price, s.State,
                s.NextBillingAt, s.Reference)).ToList()
        };
        return Results.Ok(response);
    }
}
