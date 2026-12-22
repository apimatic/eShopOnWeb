using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions as held by Maxio. Read-only: a user
/// without a Maxio customer gets an empty list — no customer is created here.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionListEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService) =>
                await HandleAsync(subscriptionService))
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService)
    {
        var httpContext = _httpContextAccessor.HttpContext;

        var userId = httpContext?.User.Identity?.Name;
        if (string.IsNullOrEmpty(userId))
        {
            return Results.Unauthorized();
        }

        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;

        var response = new ListMySubscriptionsResponse();

        var subscriptions = await subscriptionService.ListMySubscriptionsAsync(
            userId, response.CorrelationId(), cancellationToken);

        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(new SubscriptionDto
            {
                Id = subscription.Id,
                PlanHandle = subscription.PlanHandle,
                PlanName = subscription.PlanName,
                State = subscription.State,
                PriceInCents = subscription.PriceInCents,
                Currency = subscription.Currency,
                NextBillingDate = subscription.NextBillingDate,
                Reference = subscription.Reference,
                CreatedAt = subscription.CreatedAt,
            });
        }

        return Results.Ok(response);
    }
}