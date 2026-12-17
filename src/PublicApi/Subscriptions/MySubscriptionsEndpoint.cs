using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
                async (HttpContext httpContext, ISubscriptionBillingService service, ICallerIdentityResolver identityResolver, CancellationToken cancellationToken) =>
                    await HandleAsync(httpContext, service, identityResolver, cancellationToken))
            .RequireAuthorization()
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        HttpContext httpContext,
        ISubscriptionBillingService service,
        ICallerIdentityResolver identityResolver,
        CancellationToken cancellationToken = default)
    {
        var correlationId = Guid.NewGuid();
        var caller = await identityResolver.ResolveAsync(httpContext.User, cancellationToken);
        if (caller is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var outcome = await service.GetMySubscriptionsAsync(caller, cancellationToken);
            var response = new MySubscriptionsResponse(correlationId)
            {
                Customer = outcome.Customer,
                Subscriptions = outcome.Subscriptions.ToList()
            };

            return Results.Ok(response);
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.FromException(exception, correlationId);
        }
    }
}
