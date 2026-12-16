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
/// Restarts one of the signed-in shopper's canceled Maxio subscriptions.
/// </summary>
public class RestartSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public RestartSubscriptionEndpoint(MaxioAdvancedBillingClient client, IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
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

            var response = await MaxioCall.ExecuteAsync<SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(
                    new ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = request.SubscriptionId,
                        Body = new ReactivateSubscriptionRequest
                        {
                            Resume = true,
                            PreserveBalance = true
                        }
                    },
                    cancellationToken: cancellationToken),
                error => error.TryGetErrorListResponseModel(out var model)
                    ? MaxioHelpers.DescribeErrorList(model)
                    : null);

            var subscription = response.Subscription
                               ?? throw new MaxioProviderException(null, "Maxio did not return the subscription.");

            return Results.Ok(MaxioHelpers.MapSubscription(subscription));
        }
        catch (MaxioProviderException exception) when (exception.StatusCode is null)
        {
            var settled = await MaxioHelpers.TrySettleSubscriptionAsync(
                _client,
                request.SubscriptionId,
                subscription => subscription.State == SubscriptionState.Active
                                || subscription.State == SubscriptionState.Trialing,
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
