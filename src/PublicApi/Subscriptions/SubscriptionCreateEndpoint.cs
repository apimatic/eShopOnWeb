using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribes the calling shopper to one of the plans in the configured product family.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionCreateEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointSupport.AuthenticationScheme)] async
            (SubscribeRequest request, ISubscriptionBillingService billingService) =>
                await HandleAsync(request, billingService))
            .Produces<SubscriptionDetailResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionBillingService billingService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var userId = SubscriptionEndpointSupport.UserId(httpContext);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        using var deadline = SubscriptionEndpointSupport.Deadline(httpContext);
        var response = await billingService.SubscribeAsync(
            userId, userId, request.PlanHandle, deadline.Token);
        return Results.Ok(response);
    }
}
