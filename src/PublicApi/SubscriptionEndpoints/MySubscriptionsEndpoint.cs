using System.Linq;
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
/// Lists the authenticated shopper's Maxio subscriptions.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor)
    {
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBillingService billingService) =>
            {
                return await HandleAsync(billingService);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionBillingService billingService)
    {
        var request = new MySubscriptionsRequest();
        var user = await BillingEndpointIdentity.ResolveAsync(
            _httpContextAccessor.HttpContext?.User,
            _userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var result = await billingService.GetMySubscriptionsAsync(
            user,
            _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        var response = new MySubscriptionsResponse(request.CorrelationId())
        {
            PendingCount = result.PendingCount,
            SkippedCount = result.SkippedCount
        };
        response.Subscriptions.AddRange(result.Subscriptions.Select(subscription => new SubscriptionDto
        {
            SubscriptionId = subscription.SubscriptionId,
            Reference = subscription.Reference,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            State = subscription.State,
            NextBillingDate = subscription.NextBillingDate,
            NextAssessmentAt = subscription.NextAssessmentAt,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit
        }));

        return Results.Ok(response);
    }
}
