using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions of the authenticated user, as recorded by the billing
/// system of record (Maxio).
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext,
             UserManager<ApplicationUser> userManager,
             ISubscriptionBillingService subscriptionBillingService) =>
            {
                var caller = await SubscriptionCaller.ResolveAsync(httpContext, userManager);
                if (caller is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new ListMySubscriptionsRequest(caller.Reference), subscriptionBillingService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        try
        {
            var subscriptions = await subscriptionBillingService.ListSubscriptionsAsync(request.CustomerReference);

            response.Subscriptions.AddRange(subscriptions.Select(subscription => new SubscriptionDto
            {
                Id = subscription.Id,
                State = subscription.State,
                PlanHandle = subscription.PlanHandle,
                PlanName = subscription.PlanName,
                PriceInCents = subscription.PriceInCents,
                Interval = subscription.Interval,
                IntervalUnit = subscription.IntervalUnit,
                CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
                CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
                NextAssessmentAt = subscription.NextAssessmentAt,
                CreatedAt = subscription.CreatedAt,
                ActivatedAt = subscription.ActivatedAt
            }));

            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionErrorResults.FromMaxioException(ex);
        }
    }
}