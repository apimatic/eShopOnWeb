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
/// Subscribes the caller to a plan. Ensures the caller's Maxio customer exists first. Idempotent: when the caller
/// already holds a live subscription to the plan it is returned (200) instead of creating another (201).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, BillingCaller, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, BillingCallerResolver callers,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await callers.ResolveAsync(user, cancellationToken);
                return await HandleAsync(caller, request, billing);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(BillingCaller caller, CreateSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        var result = await billing.SubscribeAsync(caller.Customer, request.PlanHandle ?? string.Empty, caller.RequestAborted);
        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.From(result.Subscription),
            IsNew = result.Created,
        };
        return result.Created
            ? Results.Created($"api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
