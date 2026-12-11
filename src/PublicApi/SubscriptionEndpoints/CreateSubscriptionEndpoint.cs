using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the calling shopper to a plan. Idempotent per shopper and plan: a double-click, a retry or two tabs all
/// get the same subscription back (200), and Maxio holds exactly one customer and one subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext>
{
    private readonly ISubscriptionBillingService _billing;

    public CreateSubscriptionEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext httpContext) =>
            {
                return await HandleAsync(request, httpContext);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, HttpContext httpContext)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.InvalidRequest, "A planHandle is required.");
        }

        var resolver = httpContext.RequestServices.GetRequiredService<BillingShopperResolver>();
        var shopper = await resolver.ResolveAsync(httpContext.User)
            ?? throw new SubscriptionBillingException(SubscriptionBillingErrorKind.UnknownShopper,
                "The caller is not a known shopper.");

        var subscription = await _billing.SubscribeAsync(shopper, request.PlanHandle, httpContext.RequestAborted);

        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Ok(response);
    }
}
