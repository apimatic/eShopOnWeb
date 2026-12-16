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
/// Switches one of the signed-in shopper's subscriptions to another plan.
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionOperationRequest>
{
    private readonly MaxioBillingService _billing;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SwitchSubscriptionEndpoint(MaxioBillingService billing, IHttpContextAccessor httpContextAccessor)
    {
        _billing = billing;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request) =>
                await HandleAsync(new SwitchSubscriptionOperationRequest(subscriptionId, request)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionOperationRequest request)
    {
        try
        {
            var email = BillingHttp.CurrentUser(_httpContextAccessor);
            var idempotencyKey = BillingHttp.IdempotencyKey(_httpContextAccessor);
            var subscription = await _billing.SwitchPlanAsync(
                request.SubscriptionId,
                email,
                request.PlanHandle,
                idempotencyKey,
                BillingHttp.RequestAborted(_httpContextAccessor));

            return Results.Ok(subscription);
        }
        catch (BillingException exception)
        {
            return BillingHttp.Problem(exception);
        }
    }
}
