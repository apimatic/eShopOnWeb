using System.Linq;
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
/// Lists the subscriptions of the authenticated user, as recorded in Maxio
/// (Advanced Billing). Returns an empty list when the user has never subscribed.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext httpContext, UserManager<ApplicationUser> userManager,
                   IMaxioBillingService maxioBillingService) =>
            {
                var subscriber = await SubscriptionUserResolver.ResolveAsync(httpContext.User, userManager);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new ListMySubscriptionsRequest(subscriber), maxioBillingService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, IMaxioBillingService maxioBillingService)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        var subscriptions = await maxioBillingService.GetSubscriptionsAsync(request.Subscriber.CustomerReference);
        response.Subscriptions.AddRange(subscriptions.Select(subscription => new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            IsLive = subscription.IsLive,
            Reference = subscription.Reference,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            NextBillingAt = subscription.NextBillingAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            BalanceInCents = subscription.BalanceInCents
        }));

        return Results.Ok(response);
    }
}