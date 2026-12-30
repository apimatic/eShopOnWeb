using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the caller's subscriptions immediately. Idempotent: an already-canceled subscription
/// is returned unchanged.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, int, HttpContext>
{
    private readonly ISubscriptionBillingService _billing;

    public CancelSubscriptionEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext httpContext) =>
            {
                return await HandleAsync(subscriptionId, httpContext);
            })
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, HttpContext httpContext)
    {
        var response = new SubscriptionChangeResponse(Guid.NewGuid());

        var customer = await httpContext.RequestServices.GetRequiredService<BillingCustomerResolver>().ResolveAsync(httpContext.User);
        if (customer is null)
        {
            return Results.Unauthorized();
        }

        var change = await _billing.CancelAsync(customer, subscriptionId, httpContext.RequestAborted);

        response.Subscription = SubscriptionDto.From(change.Subscription);
        response.Changed = change.Changed;
        return Results.Ok(response);
    }
}
