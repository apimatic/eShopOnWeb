using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's Maxio subscriptions.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, HttpContext>
{
    private readonly ISubscriptionBillingService _billingService;

    public MySubscriptionsEndpoint(ISubscriptionBillingService billingService)
    {
        _billingService = billingService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext) =>
            {
                return await HandleAsync(new MySubscriptionsRequest(), httpContext);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, HttpContext httpContext)
    {
        var identity = httpContext.User.Identity?.Name
            ?? httpContext.User.FindFirst(ClaimTypes.Name)?.Value;

        if (string.IsNullOrWhiteSpace(identity))
        {
            return Results.Unauthorized();
        }

        var subscriptions = await _billingService.GetMySubscriptionsAsync(
            identity,
            request.CorrelationId(),
            httpContext.RequestAborted);

        var response = new MySubscriptionsResponse(request.CorrelationId());
        response.Subscriptions.AddRange(subscriptions.Select(CreateSubscriptionEndpoint.MapSubscription));

        return Results.Ok(response);
    }
}
