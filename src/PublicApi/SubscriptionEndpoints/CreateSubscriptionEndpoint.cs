using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the calling shopper (identified by the JWT) to a plan. Idempotent per shopper: a repeated
/// request returns the existing subscription instead of creating a second one.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext httpContext) =>
            {
                return await HandleAsync(request, httpContext);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, HttpContext httpContext)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());
        var subscriptionService = httpContext.RequestServices.GetRequiredService<ISubscriptionService>();
        var userManager = httpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();

        var userName = httpContext.User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        using var budget = BillingRequestBudget.Start(httpContext);
        var user = await userManager.FindByNameAsync(userName);
        var subscriber = new Subscriber(userName, user?.Email);

        var result = await subscriptionService.SubscribeAsync(subscriber, request.PlanHandle ?? string.Empty, budget.Token);

        response.Subscription = result.Subscription is null ? null : SubscriptionDto.From(result.Subscription);
        switch (result.Status)
        {
            case SubscribeStatus.Created:
                response.Status = "created";
                return Results.Created("api/my-subscriptions", response);
            case SubscribeStatus.AlreadySubscribed:
                response.Status = "already_subscribed";
                response.Message = "This account already has this subscription.";
                return Results.Ok(response);
            default:
                response.Status = "pending";
                response.Message = "The subscription request was received but is not confirmed yet. Check GET /api/my-subscriptions shortly.";
                return Results.Accepted("api/my-subscriptions", response);
        }
    }
}
