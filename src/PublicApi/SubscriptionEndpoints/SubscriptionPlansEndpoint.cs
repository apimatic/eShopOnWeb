using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the plans offered by the configured Maxio product family.
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansEndpoint.SubscriptionPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService) =>
                await HandleAsync(new SubscriptionPlansRequest(), subscriptionService))
            .Produces<SubscriptionPlansResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints")
            .WithName("ListSubscriptionPlans");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlansRequest request, ISubscriptionService subscriptionService)
    {
        try
        {
            var plans = await subscriptionService.GetPlansAsync();
            var response = new SubscriptionPlansResponse(request.CorrelationId())
            {
                Plans = plans.Select(plan => new SubscriptionPlanDto
                {
                    Handle = plan.Handle,
                    Name = plan.Name,
                    Description = plan.Description,
                    PricePointHandle = plan.PricePointHandle,
                    Price = plan.Price,
                    Currency = plan.Currency,
                    Interval = plan.Interval,
                    IntervalUnit = plan.IntervalUnit
                }).ToList()
            };
            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return Results.Problem(title: "Billing provider error", detail: ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    public class SubscriptionPlansRequest : BaseRequest
    {
    }
}
