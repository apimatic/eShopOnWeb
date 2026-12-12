using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper's subscriptions as the billing system of record reports them.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionCallerContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            ([AsParameters] SubscriptionCallerContext caller) =>
            {
                return await HandleAsync(caller);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCallerContext caller)
    {
        var customer = await BillingCustomerResolver.ResolveAsync(caller.User, caller.UserManager);
        if (customer is null)
        {
            return Results.Unauthorized();
        }

        var subscriptions = await caller.Billing.GetSubscriptionsAsync(customer, caller.CancellationToken);

        var response = new MySubscriptionsResponse();
        response.Subscriptions.AddRange(subscriptions.Subscriptions.Select(SubscriptionDto.From));
        response.PendingConfirmationPlanHandles.AddRange(subscriptions.PendingConfirmationProductHandles);
        return Results.Ok(response);
    }
}
