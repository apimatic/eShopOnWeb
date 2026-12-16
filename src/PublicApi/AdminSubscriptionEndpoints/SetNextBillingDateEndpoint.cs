using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminSubscriptionEndpoints;

public sealed class SetNextBillingDateRequest
{
    public string? Date { get; set; }
}

/// <summary>
/// Sets the date a subscriber is next billed.
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint<IResult, SetNextBillingDateRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioBillingService _billing;
    private readonly MaxioClaimStore _claims;

    public SetNextBillingDateEndpoint(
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
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SetNextBillingDateRequest request, CancellationToken cancellationToken) =>
                await HandleAsync(subscriptionId, request, cancellationToken))
            .Produces<SubscriptionDto>()
            .WithTags("AdminSubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SetNextBillingDateRequest request) =>
        HandleAsync(0, request, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        int subscriptionId,
        SetNextBillingDateRequest request,
        CancellationToken cancellationToken)
    {
        if (!MaxioText.TryParseBillingDate(request.Date, out var nextBillingAt))
        {
            return MaxioResults.Fail(400, "date is required in YYYY-MM-DD (or ISO-8601) format.");
        }

        try
        {
            var admin = await _billing.GetShopperAsync(cancellationToken);
            var before = await _billing.ReadSubscriptionAsync(subscriptionId, cancellationToken);

            var claimKey = MaxioClaimStore.ComputeKey(
                "subscriptions.next-billing-date",
                admin.Key,
                subscriptionId.ToString(CultureInfo.InvariantCulture),
                nextBillingAt.ToString("O", CultureInfo.InvariantCulture),
                before.UpdatedAt?.ToString("O"));
            var claim = await _claims.AcquireAsync(claimKey, "subscriptions.next-billing-date", cancellationToken);
            if (!claim.Acquired)
            {
                return MaxioResults.Fail(409, "This billing date request has already been processed.");
            }

            try
            {
                var response = await _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { NextBillingAt = nextBillingAt }
                        }
                    },
                    requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);

                var subscription = response.Subscription
                    ?? throw new InvalidOperationException("Maxio returned no subscription.");
                await _claims.CompleteAsync(
                    claimKey,
                    subscription.CurrentPeriodEndsAt?.ToString("O", CultureInfo.InvariantCulture),
                    cancellationToken);
                return Results.Ok(MaxioDtos.ToSubscription(subscription));
            }
            catch (ApiException<UpdateSubscriptionError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return exception.Error.TryGetErrorListResponseModel(out var body)
                    ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(body))
                    : MaxioResults.FromException(exception);
            }
            catch (SdkConnectionException)
            {
                var current = await _billing.ReadSubscriptionAsync(subscriptionId, cancellationToken);
                if (current.CurrentPeriodEndsAt is not null
                    && current.CurrentPeriodEndsAt.Value.UtcDateTime.Date == nextBillingAt.UtcDateTime.Date)
                {
                    await _claims.CompleteAsync(
                        claimKey,
                        current.CurrentPeriodEndsAt.Value.ToString("O", CultureInfo.InvariantCulture),
                        cancellationToken);
                    return Results.Ok(MaxioDtos.ToSubscription(current));
                }

                return MaxioResults.Fail(502,
                    "Maxio did not confirm the billing date change. The request may still be processed.");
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
