using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// GET /api/subscription-plans — plans available in the configured Maxio product family.
/// </summary>
public sealed class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionService, HttpContext>
{
    private readonly ILogger<ListSubscriptionPlansEndpoint> _logger;

    public ListSubscriptionPlansEndpoint(ILogger<ListSubscriptionPlansEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
                async (ISubscriptionService subscriptionService, HttpContext context) =>
                    await HandleAsync(subscriptionService, context))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .Produces<ListSubscriptionPlansResponse>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService, HttpContext context)
    {
        var correlationId = Guid.NewGuid();
        try
        {
            var plans = await subscriptionService.ListPlansAsync(context.RequestAborted);
            return Results.Ok(new ListSubscriptionPlansResponse(correlationId) { Plans = plans });
        }
        catch (Exception ex)
        {
            return BillingEndpointErrors.ToProblem(ex, _logger, correlationId, "list subscription plans");
        }
    }
}
