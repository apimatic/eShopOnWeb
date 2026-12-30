using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the calling user's subscriptions immediately.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, HttpContext, UserManager<ApplicationUser>>
{
    private readonly ISubscriptionBillingService _billing;

    public CancelSubscriptionEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext httpContext, UserManager<ApplicationUser> userManager) =>
            {
                return await HandleAsync(new CancelSubscriptionRequest(subscriptionId), httpContext, userManager);
            })
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, HttpContext httpContext, UserManager<ApplicationUser> userManager)
    {
        var subscriber = await SubscriberResolver.ResolveAsync(httpContext.User, userManager);
        if (subscriber is null)
        {
            return Results.Unauthorized();
        }

        var response = new SubscriptionChangeResponse(request.CorrelationId());
        var result = await _billing.CancelAsync(subscriber, request.SubscriptionId, httpContext.RequestAborted);

        response.Subscription = SubscriptionDto.From(result.Subscription);
        response.Changed = result.Changed;
        return Results.Ok(response);
    }
}
