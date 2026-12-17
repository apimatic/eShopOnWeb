using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the available subscription plans in the configured Maxio product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBillingService service) =>
            {
                return await HandleAsync(new ListSubscriptionPlansRequest(), service);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        ListSubscriptionPlansRequest request,
        ISubscriptionBillingService service)
    {
        try
        {
            var plans = await service.GetPlansAsync();
            var response = new ListSubscriptionPlansResponse(request.CorrelationId());
            response.Plans.AddRange(plans.Select(SubscriptionPlanDto.From));
            return Results.Ok(response);
        }
        catch (Exception ex) when (ex is MaxioApiException or HttpRequestException or TaskCanceledException)
        {
            return SubscriptionEndpointResults.FromException(ex);
        }
    }
}
