using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans (Maxio products) available in the configured product family.
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(new ListSubscriptionPlansRequest(), subscriptionBillingService);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        try
        {
            var plans = await subscriptionBillingService.GetPlansAsync();
            var response = new ListSubscriptionPlansResponse(request.CorrelationId())
            {
                SubscriptionPlans = plans.ToList()
            };

            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return MaxioErrorResults.FromMaxioException(ex);
        }
    }
}