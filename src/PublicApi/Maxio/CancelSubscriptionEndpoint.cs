using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Cancels one of the signed-in shopper's Maxio subscriptions.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CancelSubscriptionEndpoint(MaxioAdvancedBillingClient client, IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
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
            await MaxioHelpers.ReadOwnedSubscriptionAsync(
                _client, request.SubscriptionId, userName, cancellationToken);

            var response = await MaxioCall.ExecuteAsync<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest
                    {
                        SubscriptionId = request.SubscriptionId,
                        Body = new CancellationRequest
                        {
                            Subscription = new CancellationOptions()
                        }
                    },
                    cancellationToken: cancellationToken),
                MaxioHelpers.DescribeCancelError);

            var subscription = response.Subscription
                               ?? throw new MaxioProviderException(null, "Maxio did not return the subscription.");

            return Results.Ok(MaxioHelpers.MapSubscription(subscription));
        }
        catch (MaxioProviderException exception) when (exception.StatusCode is null)
        {
            var settled = await MaxioHelpers.TrySettleSubscriptionAsync(
                _client,
                request.SubscriptionId,
                subscription => subscription.State == SubscriptionState.Canceled,
                cancellationToken);

            if (settled is not null)
            {
                return Results.Ok(MaxioHelpers.MapSubscription(settled));
            }

            return MaxioResults.FromException(exception);
        }
        catch (MaxioProviderException exception)
        {
            return MaxioResults.FromException(exception);
        }
    }
}
