using System.Linq;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans available for subscription in the configured Maxio
/// product family.
/// </summary>
public class GetSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    private readonly ILogger<GetSubscriptionPlansEndpoint> _logger;

    public GetSubscriptionPlansEndpoint(ILogger<GetSubscriptionPlansEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(subscriptionBillingService);
            })
           .RequireAuthorization()
           .Produces<ListSubscriptionPlansResponse>()
           .Produces(StatusCodes.Status401Unauthorized)
           .Produces(StatusCodes.Status502BadGateway)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionBillingService subscriptionBillingService)
    {
        try
        {
            var plans = await subscriptionBillingService.GetSubscriptionPlansAsync();

            var response = new ListSubscriptionPlansResponse();
            response.SubscriptionPlans.AddRange(plans.Select(Map));

            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogError(ex, "Maxio API failure while listing subscription plans.");
            return Results.Json(
                new ErrorDetails { StatusCode = StatusCodes.Status502BadGateway, Message = ex.Message },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    internal static SubscriptionPlanDto Map(SubscriptionPlan plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        Taxable = plan.Taxable
    };
}