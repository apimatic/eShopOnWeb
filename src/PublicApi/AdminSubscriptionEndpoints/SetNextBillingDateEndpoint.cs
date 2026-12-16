using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminSubscriptionEndpoints;

/// <summary>
/// Sets the date on which a subscriber is next billed.
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint<IResult, NextBillingDateOperationRequest>
{
    private readonly MaxioBillingService _billing;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SetNextBillingDateEndpoint(MaxioBillingService billing, IHttpContextAccessor httpContextAccessor)
    {
        _billing = billing;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SetNextBillingDateRequest request) =>
                await HandleAsync(new NextBillingDateOperationRequest(subscriptionId, request)))
            .Produces<SubscriptionDto>()
            .WithTags("AdminSubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(NextBillingDateOperationRequest request)
    {
        try
        {
            var idempotencyKey = BillingHttp.IdempotencyKey(_httpContextAccessor);
            var subscription = await _billing.SetNextBillingDateAsync(
                request.SubscriptionId,
                request.Date,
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
