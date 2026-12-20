using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Lists the authenticated shopper's subscriptions, read from Maxio (system of record).
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MySubscriptionListRequest, HttpContext>
{
    private readonly ISubscriptionService _subscriptionService;
    private readonly ILogger<MySubscriptionListEndpoint> _logger;

    public MySubscriptionListEndpoint(ISubscriptionService subscriptionService, ILogger<MySubscriptionListEndpoint> logger)
    {
        _subscriptionService = subscriptionService;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext context, CancellationToken _) =>
                await HandleAsync(new MySubscriptionListRequest(), context))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionListRequest request, HttpContext context)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        try
        {
            response.Subscriptions.AddRange(await _subscriptionService.ListMySubscriptionsAsync(context.User, context.RequestAborted));
        }
        catch (Exception ex)
        {
            return SubscriptionErrorResult.Create(ex, _logger, request.CorrelationId());
        }

        return Results.Ok(response);
    }
}
