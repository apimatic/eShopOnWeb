using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlansEndpoint : IEndpoint<IResult, IMaxioBillingService>
{
    private readonly ILogger<SubscriptionPlansEndpoint> _logger;

    public SubscriptionPlansEndpoint(ILogger<SubscriptionPlansEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            async (IMaxioBillingService billingService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(billingService, cancellationToken);
            })
            .RequireAuthorization()
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(IMaxioBillingService billingService)
    {
        return HandleAsync(billingService, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        IMaxioBillingService billingService,
        CancellationToken cancellationToken)
    {
        try
        {
            var plans = await billingService.GetPlansAsync(cancellationToken);
            var response = new SubscriptionPlansResponse();
            response.Plans.AddRange(plans.Select(SubscriptionDtoMapper.ToDto));
            return Results.Ok(response);
        }
        catch (Exception exception) when (exception is MaxioApiException or SubscriptionPlanNotFoundException or SubscriptionValidationException)
        {
            return SubscriptionEndpointResults.ToErrorResult(exception, _logger);
        }
    }
}
