using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class PauseSubscriptionRequestDto
{
    public PauseSubscriptionRequestDto(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; }
}

/// <summary>
/// Places one of the signed-in shopper's subscriptions on hold.
/// </summary>
public class PauseSubscriptionEndpoint : IEndpoint<IResult, PauseSubscriptionRequestDto>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioBillingService _billing;
    private readonly MaxioClaimStore _claims;

    public PauseSubscriptionEndpoint(
        MaxioAdvancedBillingClient client,
        MaxioBillingService billing,
        MaxioClaimStore claims)
    {
        _client = client;
        _billing = billing;
        _claims = claims;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            async (int subscriptionId, CancellationToken cancellationToken) =>
                await HandleAsync(new PauseSubscriptionRequestDto(subscriptionId), cancellationToken))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });
    }

    public Task<IResult> HandleAsync(PauseSubscriptionRequestDto request) =>
        HandleAsync(request, CancellationToken.None);

    public async Task<IResult> HandleAsync(PauseSubscriptionRequestDto request, CancellationToken cancellationToken)
    {
        try
        {
            var shopper = await _billing.GetShopperAsync(cancellationToken);
            var customer = await _billing.ResolveCustomerAsync(shopper, cancellationToken);
            if (customer.Id is null
                || !await _billing.IsOwnedAsync(customer.Id.Value, request.SubscriptionId, cancellationToken))
            {
                return MaxioResults.Fail(404, "Subscription not found.");
            }

            var before = await _billing.ReadSubscriptionAsync(request.SubscriptionId, cancellationToken);
            var claimKey = MaxioClaimStore.ComputeKey(
                "subscriptions.pause", shopper.Key, request.SubscriptionId.ToString(), before.UpdatedAt?.ToString("O"));
            var claim = await _claims.AcquireAsync(claimKey, "subscriptions.pause", cancellationToken);
            if (!claim.Acquired)
            {
                return MaxioResults.Fail(409, "This pause request has already been processed.");
            }

            try
            {
                var response = await _client.SubscriptionStatus.PauseSubscription(
                    new PauseSubscriptionRequest
                    {
                        SubscriptionId = request.SubscriptionId,
                        Body = new PauseRequest()
                    },
                    requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);

                var subscription = response.Subscription
                    ?? throw new InvalidOperationException("Maxio returned no subscription.");
                await _claims.CompleteAsync(claimKey, subscription.State?.Value, cancellationToken);
                return Results.Ok(MaxioDtos.ToSubscription(subscription));
            }
            catch (ApiException<PauseSubscriptionError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return exception.Error.TryGetErrorListResponseModel(out var body)
                    ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(body))
                    : MaxioResults.FromException(exception);
            }
            catch (SdkConnectionException)
            {
                var current = await _billing.ReadSubscriptionAsync(request.SubscriptionId, cancellationToken);
                if (current.State == SubscriptionState.OnHold)
                {
                    await _claims.CompleteAsync(claimKey, current.State?.Value, cancellationToken);
                    return Results.Ok(MaxioDtos.ToSubscription(current));
                }

                return MaxioResults.Fail(502,
                    "Maxio did not confirm the pause. The request may still be processed.");
            }
            catch (Exception exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return MaxioResults.FromException(exception);
            }
        }
        catch (Exception exception)
        {
            return MaxioResults.FromException(exception);
        }
    }
}
