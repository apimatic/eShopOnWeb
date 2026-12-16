using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SwitchPlanRequest
{
    public SwitchPlanRequest(int subscriptionId, string? planHandle)
    {
        SubscriptionId = subscriptionId;
        PlanHandle = planHandle;
    }

    public int SubscriptionId { get; }

    public string? PlanHandle { get; }
}

/// <summary>
/// Switches one of the signed-in shopper's subscriptions to another plan.
/// </summary>
public class SwitchPlanEndpoint : IEndpoint<IResult, SwitchPlanRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioBillingService _billing;
    private readonly MaxioClaimStore _claims;

    public SwitchPlanEndpoint(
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
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            async (int subscriptionId, SwitchPlanBody body, CancellationToken cancellationToken) =>
                await HandleAsync(new SwitchPlanRequest(subscriptionId, body.PlanHandle), cancellationToken))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });
    }

    public Task<IResult> HandleAsync(SwitchPlanRequest request) =>
        HandleAsync(request, CancellationToken.None);

    public async Task<IResult> HandleAsync(SwitchPlanRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return MaxioResults.Fail(400, "planHandle is required.");
        }

        var newHandle = request.PlanHandle.Trim();

        try
        {
            var shopper = await _billing.GetShopperAsync(cancellationToken);
            var customer = await _billing.ResolveCustomerAsync(shopper, cancellationToken);
            if (customer.Id is null
                || !await _billing.IsOwnedAsync(customer.Id.Value, request.SubscriptionId, cancellationToken))
            {
                return MaxioResults.Fail(404, "Subscription not found.");
            }

            var plan = await _billing.FindPlanByHandleAsync(newHandle, cancellationToken);
            if (plan is null)
            {
                return MaxioResults.Fail(400, $"Plan '{newHandle}' is not available.");
            }

            var subscription = await _billing.ReadSubscriptionAsync(request.SubscriptionId, cancellationToken);
            if (string.Equals(subscription.Product?.Handle, newHandle, StringComparison.Ordinal))
            {
                return MaxioResults.Fail(400, "The subscription is already on that plan.");
            }

            var claimKey = MaxioClaimStore.ComputeKey(
                "subscriptions.switch", shopper.Key, request.SubscriptionId.ToString(), newHandle, subscription.UpdatedAt?.ToString("O"));
            var claim = await _claims.AcquireAsync(claimKey, "subscriptions.switch", cancellationToken);
            if (!claim.Acquired)
            {
                return MaxioResults.Fail(409, "This plan switch has already been processed.");
            }

            try
            {
                var state = subscription.State;
                Subscription result;

                if (state == SubscriptionState.Active || state == SubscriptionState.Trialing)
                {
                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = request.SubscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = newHandle }
                            }
                        },
                        requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);
                    result = migrated.Subscription
                        ?? throw new InvalidOperationException("Maxio returned no subscription.");
                }
                else if (state == SubscriptionState.OnHold)
                {
                    await _client.SubscriptionStatus.ResumeSubscription(
                        new ResumeSubscriptionRequest { SubscriptionId = request.SubscriptionId },
                        requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);

                    var migrated = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = request.SubscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = newHandle }
                            }
                        },
                        requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);
                    result = migrated.Subscription
                        ?? throw new InvalidOperationException("Maxio returned no subscription.");
                }
                else
                {
                    await _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = request.SubscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = newHandle }
                            }
                        },
                        requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);

                    var reactivated = await _client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest
                        {
                            SubscriptionId = request.SubscriptionId,
                            Body = new ReactivateSubscriptionRequest()
                        },
                        requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);
                    result = reactivated.Subscription
                        ?? throw new InvalidOperationException("Maxio returned no subscription.");
                }

                await _claims.CompleteAsync(claimKey, result.Product?.Handle, cancellationToken);
                return Results.Ok(MaxioDtos.ToSubscription(result));
            }
            catch (ApiException<MigrateSubscriptionProductError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return exception.Error.TryGetErrorListResponseModel(out var body)
                    ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(body))
                    : MaxioResults.FromException(exception);
            }
            catch (ApiException<UpdateSubscriptionError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return exception.Error.TryGetErrorListResponseModel(out var body)
                    ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(body))
                    : MaxioResults.FromException(exception);
            }
            catch (ApiException<ReactivateSubscriptionError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return exception.Error.TryGetErrorListResponseModel(out var body)
                    ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(body))
                    : MaxioResults.FromException(exception);
            }
            catch (ApiException<ResumeSubscriptionError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return exception.Error.TryGetErrorListResponseModel(out var body)
                    ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(body))
                    : MaxioResults.FromException(exception);
            }
            catch (SdkConnectionException)
            {
                var current = await _billing.ReadSubscriptionAsync(request.SubscriptionId, cancellationToken);
                if (string.Equals(current.Product?.Handle, newHandle, StringComparison.Ordinal)
                    && (current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing))
                {
                    await _claims.CompleteAsync(claimKey, current.Product?.Handle, cancellationToken);
                    return Results.Ok(MaxioDtos.ToSubscription(current));
                }

                return MaxioResults.Fail(502,
                    "Maxio did not confirm the plan switch. The request may still be processed.");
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

public sealed class SwitchPlanBody
{
    public string? PlanHandle { get; set; }
}
