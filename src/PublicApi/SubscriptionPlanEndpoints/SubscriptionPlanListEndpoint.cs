using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

/// <summary>
/// Lists the available plans from the configured Maxio product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService) => await HandleAsync(subscriptionService))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithSummary("Lists available subscription plans");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService)
    {
        try
        {
            var plans = await subscriptionService.ListPlansAsync();
            var response = new ListSubscriptionPlansResponse
            {
                Plans = plans.Select(p => new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit,
                    RequiresPaymentMethod = p.RequiresPaymentMethod
                }).ToList()
            };

            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return UpstreamError(ex);
        }
    }

    internal static IResult UpstreamError(MaxioApiException ex) =>
        Results.Json(new ErrorDetails
        {
            StatusCode = StatusCodes.Status502BadGateway,
            Message = $"The billing service could not complete the request: {ex.Message}"
        }, statusCode: StatusCodes.Status502BadGateway);
}
