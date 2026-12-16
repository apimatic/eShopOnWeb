using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Returns one of the signed-in shopper's Maxio subscriptions, including whether it is paid.
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public GetSubscriptionEndpoint(MaxioAdvancedBillingClient client, IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId) =>
                {
                    return await HandleAsync(new SubscriptionRequest(subscriptionId));
                })
            .Produces<SubscriptionDto>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscriptionRequest request)
    {
        var context = _httpContextAccessor.HttpContext;
        var userName = MaxioHelpers.RequireUserName(context!);
        var cancellationToken = MaxioHelpers.GetCancellationToken(context);

        try
        {
            var subscription = await MaxioHelpers.ReadOwnedSubscriptionAsync(
                _client, request.SubscriptionId, userName, cancellationToken);

            return Results.Ok(MaxioHelpers.MapSubscription(subscription));
        }
        catch (MaxioProviderException exception)
        {
            return MaxioResults.FromException(exception);
        }
    }
}
