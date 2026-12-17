using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeSubscriptionRequest, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                async (SubscribeSubscriptionRequest request, ISubscriptionBillingService billingService) =>
                    await HandleAsync(request, billingService))
            .Produces<SubscribeSubscriptionResponse>()
            .RequireAuthorization(policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser())
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscribeSubscriptionRequest request,
        ISubscriptionBillingService billingService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var userName = httpContext?.User.FindFirst(ClaimTypes.Name)?.Value ?? httpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        var token = httpContext?.RequestAborted ?? default;
        try
        {
            var result = await billingService.SubscribeAsync(userName, request.PlanHandle, token);
            var response = new SubscribeSubscriptionResponse(request.CorrelationId())
            {
                Created = result.Created,
                Subscription = result.Subscription
            };
            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (System.Exception ex)
        {
            return SubscriptionEndpointResults.MapException(ex);
        }
    }
}
