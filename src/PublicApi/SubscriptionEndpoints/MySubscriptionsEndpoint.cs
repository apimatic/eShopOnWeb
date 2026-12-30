using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the calling shopper's subscriptions (identity from the bearer token).
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, BillingCallerResolver callers, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await callers.ResolveAsync(user);
                return await HandleAsync(new MySubscriptionsRequest(caller) { CancellationToken = cancellationToken }, billing);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionBillingService billing)
    {
        var response = new MySubscriptionsResponse(request.CorrelationId());
        response.Subscriptions.AddRange(await billing.GetSubscriptionsAsync(request.Caller, request.CancellationToken));
        return Results.Ok(response);
    }
}

public class MySubscriptionsRequest : BaseRequest
{
    public MySubscriptionsRequest(BillingCustomer caller)
    {
        Caller = caller;
    }

    public BillingCustomer Caller { get; }
    public CancellationToken CancellationToken { get; init; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionsResponse()
    {
    }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
