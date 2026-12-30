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
/// Subscribes the calling shopper to a plan. Idempotent: repeating the request (double click, retry,
/// dropped connection) returns the same subscription instead of creating a second one.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, BillingCustomerIdentity, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, ShopperIdentityResolver identities,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var shopper = await identities.ResolveAsync(user);
                if (shopper is null)
                    return Results.Unauthorized();
                return await HandleAsync(request, shopper, billing, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, BillingCustomerIdentity shopper, ISubscriptionBillingService billing)
        => HandleAsync(request, shopper, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, BillingCustomerIdentity shopper,
        ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var outcome = await billing.SubscribeAsync(shopper, request.PlanHandle, cancellationToken);
        response.Subscription = outcome.Subscription.ToDto();
        response.Created = outcome.Changed;

        return outcome.Changed
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
