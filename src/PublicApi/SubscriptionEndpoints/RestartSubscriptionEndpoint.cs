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
/// Restarts one of the signed-in shopper's cancelled subscriptions.
/// </summary>
public class RestartSubscriptionEndpoint : IEndpoint<IResult, SubscriptionIdRequest>
{
    private readonly MaxioBillingService _billing;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public RestartSubscriptionEndpoint(MaxioBillingService billing, IHttpContextAccessor httpContextAccessor)
    {
        _billing = billing;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId) => await HandleAsync(new SubscriptionIdRequest(subscriptionId)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionIdRequest request)
    {
        try
        {
            var email = BillingHttp.CurrentUser(_httpContextAccessor);
            var idempotencyKey = BillingHttp.IdempotencyKey(_httpContextAccessor);
            var subscription = await _billing.RestartAsync(
                request.SubscriptionId,
                email,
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
