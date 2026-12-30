using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans shoppers can subscribe to (the products of the configured Maxio family).
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, SubscriptionBillingService>
{
    private readonly ILogger<ListSubscriptionPlansEndpoint> _logger;

    public ListSubscriptionPlansEndpoint(ILogger<ListSubscriptionPlansEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriptionBillingService billing, CancellationToken requestAborted) =>
            {
                var request = new ListSubscriptionPlansRequest { Caller = SubscriptionCaller.From(user, requestAborted) };
                return await HandleAsync(request, billing);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .Produces<BillingErrorResponse>(StatusCodes.Status502BadGateway)
            .Produces<BillingErrorResponse>(StatusCodes.Status503ServiceUnavailable)
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, SubscriptionBillingService billing) =>
        SubscriptionEndpointSupport.RunAsync(request, _logger, async caller =>
        {
            var catalog = await billing.GetPlansAsync(caller.RequestAborted);
            var response = new ListSubscriptionPlansResponse(request.CorrelationId())
            {
                IsComplete = catalog.IsComplete,
            };
            response.Plans.AddRange(catalog.Plans);
            return Results.Ok(response);
        });
}
