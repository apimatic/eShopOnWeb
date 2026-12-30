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
/// Lists the calling shopper's subscriptions (plan, price, state, next billing date), newest first.
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, SubscriptionBillingService>
{
    private readonly ILogger<ListMySubscriptionsEndpoint> _logger;

    public ListMySubscriptionsEndpoint(ILogger<ListMySubscriptionsEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriptionBillingService billing, CancellationToken requestAborted) =>
            {
                var request = new ListMySubscriptionsRequest { Caller = SubscriptionCaller.From(user, requestAborted) };
                return await HandleAsync(request, billing);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces<BillingErrorResponse>(StatusCodes.Status502BadGateway)
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(ListMySubscriptionsRequest request, SubscriptionBillingService billing) =>
        SubscriptionEndpointSupport.RunAsync(request, _logger, async caller =>
        {
            var subscriptions = await billing.GetMySubscriptionsAsync(caller.UserName, caller.RequestAborted);
            var response = new ListMySubscriptionsResponse(request.CorrelationId());
            response.Subscriptions.AddRange(subscriptions);
            return Results.Ok(response);
        });
}
