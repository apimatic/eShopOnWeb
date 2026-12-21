using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions belonging to the JWT caller, as held by the billing system
/// of record.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, MySubscriptionsListRequest, ISubscriptionBillingService>
{
    private readonly ILogger<MySubscriptionsListEndpoint> _logger;

    public MySubscriptionsListEndpoint(ILogger<MySubscriptionsListEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context,
             ISubscriptionBillingService billing,
             UserManager<ApplicationUser> userManager) =>
            {
                var userName = context.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userName))
                {
                    return Results.Unauthorized();
                }

                var user = await userManager.FindByNameAsync(userName);
                if (user is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new MySubscriptionsListRequest
                {
                    UserId = user.Id,
                    Cancellation = context.RequestAborted
                }, billing);
            })
            .Produces<MySubscriptionsListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        MySubscriptionsListRequest request,
        ISubscriptionBillingService billing)
    {
        using (_logger.BeginScope("CorrelationId={CorrelationId}", request.CorrelationId()))
        {
            var subscriptions = await billing.ListMySubscriptionsAsync(request.UserId, request.Cancellation);
            var response = new MySubscriptionsListResponse(request.CorrelationId());
            response.Subscriptions.AddRange(subscriptions);
            return Results.Ok(response);
        }
    }
}
