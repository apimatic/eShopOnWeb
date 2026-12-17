using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionPlanListEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
                async (ISubscriptionBillingService billingService) => await HandleAsync(billingService))
            .Produces<SubscriptionPlansResponse>()
            .RequireAuthorization(policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser())
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionBillingService billingService)
    {
        var token = _httpContextAccessor.HttpContext?.RequestAborted ?? default;
        try
        {
            var result = await billingService.GetPlansAsync(token);
            var response = new SubscriptionPlansResponse
            {
                Plans = [.. result.Plans],
                IsPartial = result.IsPartial
            };
            return Results.Ok(response);
        }
        catch (System.Exception ex)
        {
            return SubscriptionEndpointResults.MapException(ex);
        }
    }
}
