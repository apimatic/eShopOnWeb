using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// GET /api/my-subscriptions — subscriptions for the authenticated eShopOnWeb user,
/// as recorded in Maxio Advanced Billing.
/// </summary>
public sealed class ListMySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService, HttpContext>
{
    private readonly ILogger<ListMySubscriptionsEndpoint> _logger;

    public ListMySubscriptionsEndpoint(ILogger<ListMySubscriptionsEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
                async (ISubscriptionService subscriptionService, HttpContext context) =>
                    await HandleAsync(subscriptionService, context))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .Produces<ListMySubscriptionsResponse>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService, HttpContext context)
    {
        var correlationId = Guid.NewGuid();
        var userName = context.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await subscriptionService.GetMySubscriptionsAsync(userName, context.RequestAborted);
            return Results.Ok(new ListMySubscriptionsResponse(correlationId)
            {
                Customer = result.Customer,
                Subscriptions = result.Subscriptions
            });
        }
        catch (Exception ex)
        {
            return BillingEndpointErrors.ToProblem(ex, _logger, correlationId, "list my subscriptions");
        }
    }
}
