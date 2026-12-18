using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List available subscription plans
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest>
{
    private readonly ISubscriptionBillingService _billingService;
    private readonly ILogger<ListSubscriptionPlansEndpoint> _logger;

    public ListSubscriptionPlansEndpoint(
        ISubscriptionBillingService billingService,
        ILogger<ListSubscriptionPlansEndpoint> logger)
    {
        _billingService = billingService;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (HttpContext httpContext) =>
            {
                var request = new ListSubscriptionPlansRequest
                {
                    CancellationToken = httpContext.RequestAborted
                };
                return await HandleAsync(request);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request)
    {
        try
        {
            var plans = await _billingService.GetPlansAsync(request.CancellationToken);
            var response = new ListSubscriptionPlansResponse(request.CorrelationId());
            response.Plans.AddRange(plans.Select(MapPlan));
            return Results.Ok(response);
        }
        catch (Exception ex)
        {
            if (SubscriptionEndpointResults.TryMap(ex, _logger, out var result))
            {
                return result;
            }

            throw;
        }
    }

    private static SubscriptionPlanDto MapPlan(SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            RequireCreditCard = plan.RequireCreditCard,
            Taxable = plan.Taxable,
            InitialChargeInCents = plan.InitialChargeInCents,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            TrialPriceInCents = plan.TrialPriceInCents,
            Archived = plan.Archived
        };
    }
}
