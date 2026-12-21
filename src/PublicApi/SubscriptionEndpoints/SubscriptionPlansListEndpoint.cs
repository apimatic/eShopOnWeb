using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the plans Maxio offers for the configured product family.
/// </summary>
public class SubscriptionPlansListEndpoint : IEndpoint<IResult, SubscriptionPlansListRequest, ISubscriptionBillingService>
{
    private readonly ILogger<SubscriptionPlansListEndpoint> _logger;

    public SubscriptionPlansListEndpoint(ILogger<SubscriptionPlansListEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, ISubscriptionBillingService billing) =>
            {
                return await HandleAsync(new SubscriptionPlansListRequest(context.RequestAborted), billing);
            })
            .Produces<SubscriptionPlansListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscriptionPlansListRequest request,
        ISubscriptionBillingService billing)
    {
        using (_logger.BeginScope("CorrelationId={CorrelationId}", request.CorrelationId()))
        {
            var result = await billing.ListPlansAsync(request.Cancellation);
            var response = new SubscriptionPlansListResponse(request.CorrelationId())
            {
                MayBeTruncated = result.MayBeTruncated
            };
            response.Plans.AddRange(result.Plans);
            return Results.Ok(response);
        }
    }
}
