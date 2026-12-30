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
/// Cancels one of the calling shopper's subscriptions immediately. Repeating the request once it is
/// canceled returns it unchanged (<c>changed: false</c>).
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, SubscriptionBillingService>
{
    private readonly ILogger<CancelSubscriptionEndpoint> _logger;

    public CancelSubscriptionEndpoint(ILogger<CancelSubscriptionEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionBillingService billing, CancellationToken requestAborted) =>
            {
                var request = new CancelSubscriptionRequest(subscriptionId)
                {
                    Caller = SubscriptionCaller.From(user, requestAborted),
                };
                return await HandleAsync(request, billing);
            })
            .Produces<CancelSubscriptionResponse>()
            .Produces<BillingErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<BillingErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<BillingErrorResponse>(StatusCodes.Status504GatewayTimeout)
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(CancelSubscriptionRequest request, SubscriptionBillingService billing) =>
        SubscriptionEndpointSupport.RunAsync(request, _logger, async caller =>
        {
            var outcome = await billing.CancelAsync(caller.UserName, request.SubscriptionId, caller.RequestAborted);
            return Results.Ok(new CancelSubscriptionResponse(request.CorrelationId())
            {
                Subscription = outcome.Subscription,
                Changed = outcome.Changed,
            });
        });
}
