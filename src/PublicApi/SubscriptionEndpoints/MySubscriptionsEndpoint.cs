using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists subscriptions for the authenticated user
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext,
                ISubscriptionBillingService subscriptionBillingService,
                CancellationToken cancellationToken) =>
            {
                var request = new MySubscriptionsRequest
                {
                    UserName = httpContext.User.Identity?.Name
                };

                return await HandleAsync(request, subscriptionBillingService, cancellationToken);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(
        MySubscriptionsRequest request,
        ISubscriptionBillingService subscriptionBillingService)
    {
        return HandleAsync(request, subscriptionBillingService, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        MySubscriptionsRequest request,
        ISubscriptionBillingService subscriptionBillingService,
        CancellationToken cancellationToken)
    {
        var response = new MySubscriptionsResponse(request.CorrelationId());
        var subscriptions = await subscriptionBillingService.GetSubscriptionsAsync(
            request.UserName ?? string.Empty,
            cancellationToken);

        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDtoMapper.MapSubscription));

        return Results.Ok(response);
    }
}
