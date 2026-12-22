using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions belonging to the authenticated shopper, as recorded by Maxio.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, MySubscriptionsListRequest, IMaxioSubscriptionService>
{
    private readonly ILogger<MySubscriptionsListEndpoint> _logger;

    public MySubscriptionsListEndpoint(ILogger<MySubscriptionsListEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioSubscriptionService subscriptionService, HttpContext httpContext) =>
            {
                var subscriber = SubscriptionEndpointsSupport.ResolveSubscriber(httpContext.User);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                try
                {
                    return await HandleAsync(new MySubscriptionsListRequest { Subscriber = subscriber }, subscriptionService);
                }
                catch (Exception ex)
                {
                    return SubscriptionEndpointsSupport.ToResult(ex, _logger);
                }
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsListRequest request, IMaxioSubscriptionService subscriptionService)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        if (request.Subscriber is null)
        {
            return Results.Unauthorized();
        }

        var subscriptions = await subscriptionService.GetSubscriptionsAsync(request.Subscriber);
        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(SubscriptionEndpointsSupport.ToDto(subscription));
        }

        return Results.Ok(response);
    }
}