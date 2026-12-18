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

public class MySubscriptionsEndpoint : IEndpoint<IResult, IMaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<MySubscriptionsEndpoint> _logger;

    public MySubscriptionsEndpoint(
        IHttpContextAccessor httpContextAccessor,
        ILogger<MySubscriptionsEndpoint> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            async (IMaxioBillingService billingService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(billingService, cancellationToken);
            })
            .RequireAuthorization()
            .Produces<MySubscriptionsResponse>()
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
        if (!SubscriptionEndpointResults.TryGetCaller(_httpContextAccessor.HttpContext, out var caller, out var errorResult))
        {
            return errorResult!;
        }

        try
        {
            var subscriptions = await billingService.GetSubscriptionsAsync(caller!.Reference, cancellationToken);
            var response = new MySubscriptionsResponse();
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDtoMapper.ToDto));
            return Results.Ok(response);
        }
        catch (Exception exception) when (exception is MaxioApiException or SubscriptionPlanNotFoundException or SubscriptionValidationException)
        {
            return SubscriptionEndpointResults.ToErrorResult(exception, _logger);
        }
    }
}
