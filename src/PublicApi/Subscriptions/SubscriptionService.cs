using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Creates and lists subscriptions for the authenticated eShopOnWeb user.</summary>
public sealed class SubscriptionService(
    MaxioAdvancedBillingClient client,
    MaxioPlanCatalog plans,
    MaxioCustomerService customers,
    BillingClaimStore claims,
    ILogger<SubscriptionService> logger)
{
    public static string ClaimKey(string userName, string planHandle) => "sub:" + userName + ":" + planHandle;
    public static string BuildSubscriptionReference(string userName, string planHandle) =>
        "eshop-subscription:" + userName + ":" + planHandle;

    public async Task<SubscriptionDto> SubscribeAsync(
        string userName, string? planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingRequestException("Select a subscription plan first.");

        var plan = await plans.ResolveAsync(planHandle, cancellationToken);
        if (plan is null)
            throw new BillingRequestException("The selected subscription plan is not available.");

        var key = ClaimKey(userName, plan.Handle);
        var reference = BuildSubscriptionReference(userName, plan.Handle);
        var existing = await claims.GetAsync(key, cancellationToken);
        if (existing is not null) return await ResultFromClaimAsync(existing, cancellationToken);

        var claim = new BillingClaim(key, "subscription", userName, reference, plan.Handle);
        if (!await claims.TryAcquireAsync(claim, cancellationToken))
        {
            var winner = await claims.WaitForCompletionAsync(key, cancellationToken);
            return await ResultFromClaimAsync(winner, cancellationToken);
        }

        var customerId = await customers.EnsureCustomerAsync(userName, cancellationToken);
        using var budget = MaxioCallBudget.Create(cancellationToken);

        SubscriptionDto? result;
        try
        {
            result = await FindSubscriptionByReferenceAsync(reference, budget.Token);
        }
        catch (BillingProviderException)
        {
            await claims.ReleaseAsync(claim, cancellationToken);
            throw;
        }

        if (result is null)
        {
            try
            {
                var response = await client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                ProductPricePointId = plan.PricePointId,
                                Reference = reference,
                                // The catalog does not require a card; invoice collection lets
                                // Maxio enroll the shopper without capturing payment details.
                                PaymentCollectionMethod = CollectionMethod.Invoice
                            }
                        }
                    },
                    cancellationToken: budget.Token);

                var subscription = response.Subscription ?? throw new BillingProviderException(
                    "Maxio created a subscription without returning its details.", 502);
                result = Map(subscription);
            }
            catch (ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> ex)
            {
                logger.LogWarning("Maxio subscription creation failed (HTTP {Status}): {Detail}",
                    (int)ex.StatusCode, MaxioErrorDescriptions.Describe(ex));
                result = await ReconcileAsync(reference, cancellationToken, claim);
                if (result is null)
                {
                    await claims.ReleaseAsync(claim, cancellationToken);
                    throw new BillingProviderException("The subscription could not be created. Please try again.", (int)ex.StatusCode);
                }
            }
            catch (ResponseDeserializationException ex)
            {
                logger.LogError(ex, "Maxio subscription creation returned an unreadable body (HTTP {Status}).", (int)ex.StatusCode);
                if ((int)ex.StatusCode is >= 200 and < 300)
                    result = await ReconcileAsync(reference, cancellationToken, claim);
                if (result is null)
                {
                    await claims.ReleaseAsync(claim, cancellationToken);
                    throw new BillingProviderException("The subscription could not be created. Please try again.", (int)ex.StatusCode);
                }
            }
            catch (SdkTimeoutException ex)
            {
                logger.LogWarning(ex, "Maxio subscription creation timed out; reconciling by reference.");
                result = await ReconcileAsync(reference, cancellationToken, claim);
            }
            catch (SdkConnectionException ex)
            {
                logger.LogWarning(ex, "Maxio subscription creation lost its connection; reconciling by reference.");
                result = await ReconcileAsync(reference, cancellationToken, claim);
            }
            catch (AuthSchemeException ex)
            {
                logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
                await claims.ReleaseAsync(claim, cancellationToken);
                throw new BillingProviderException("Subscription billing is temporarily unavailable.");
            }
        }

        if (result is null)
        {
            claim.MarkUnknown();
            await claims.SaveAsync(claim, cancellationToken);
            throw new BillingProviderException(
                "Subscription enrollment is being processed. Please check your subscriptions shortly.", 502);
        }

        if (string.IsNullOrEmpty(result.PlanHandle)) result.PlanHandle = plan.Handle;
        claim.CompleteSubscription(result.Id, result.PlanName, result.PriceInCents, result.NextBillingAt);
        await claims.SaveAsync(claim, cancellationToken);
        logger.LogInformation("Subscription {SubscriptionId} is active for {User} on {Plan}.",
            result.Id, userName, plan.Handle);
        return result;
    }

    public async Task<(List<SubscriptionDto> Subscriptions, bool Truncated)> ListAsync(
        string userName, CancellationToken cancellationToken)
    {
        var customerKey = MaxioCustomerService.ClaimKey(userName);
        var claim = await claims.GetAsync(customerKey, cancellationToken);
        int? customerId = claim?.State == BillingClaim.StateCompleted ? claim.MaxioCustomerId : null;
        customerId ??= await customers.ResolveCustomerIdAsync(
            MaxioCustomerService.CustomerReference(userName), cancellationToken);
        if (customerId is null) return (new List<SubscriptionDto>(), false);

        using var budget = MaxioCallBudget.Create(cancellationToken);
        IReadOnlyList<SubscriptionResponse> response;
        try
        {
            response = await client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: budget.Token);
        }
        catch (ApiException<RawError> ex)
        {
            logger.LogWarning("Maxio subscription listing failed (HTTP {Status}): {Detail}",
                (int)ex.StatusCode, MaxioErrorDescriptions.Describe(ex));
            throw new BillingProviderException("Your subscriptions could not be loaded. Please try again.", (int)ex.StatusCode);
        }
        catch (ResponseDeserializationException ex)
        {
            logger.LogError(ex, "Maxio subscription listing returned an unreadable body (HTTP {Status}).", (int)ex.StatusCode);
            throw new BillingProviderException("Your subscriptions could not be loaded. Please try again.", (int)ex.StatusCode);
        }
        catch (SdkTimeoutException ex)
        {
            logger.LogWarning(ex, "Maxio subscription listing timed out.");
            throw new BillingProviderException("Your subscriptions could not be loaded. Please try again.");
        }
        catch (SdkConnectionException ex)
        {
            logger.LogWarning(ex, "Maxio subscription listing could not be reached.");
            throw new BillingProviderException("Your subscriptions could not be loaded. Please try again.");
        }
        catch (AuthSchemeException ex)
        {
            logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
            throw new BillingProviderException("Subscription billing is temporarily unavailable.");
        }

        return (response.Where(r => r.Subscription is not null).Select(r => Map(r.Subscription!)).ToList(), false);
    }

    /// <summary>A genuine 404 means the subscription does not exist; an unreadable answer is an error.</summary>
    private async Task<SubscriptionDto?> FindSubscriptionByReferenceAsync(
        string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription is null ? null : Map(response.Subscription);
        }
        catch (ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> ex)
        {
            if (ex.Error.TryGetNoContent(out _)) return null;
            logger.LogWarning("Maxio subscription lookup failed (HTTP {Status}): {Detail}",
                (int)ex.StatusCode, MaxioErrorDescriptions.Describe(ex));
            throw new BillingProviderException("The subscription could not be checked. Please try again.", (int)ex.StatusCode);
        }
        catch (ResponseDeserializationException ex)
        {
            logger.LogError(ex, "Maxio subscription lookup returned an unreadable body (HTTP {Status}).", (int)ex.StatusCode);
            throw new BillingProviderException("The subscription could not be checked. Please try again.", (int)ex.StatusCode);
        }
        catch (SdkTimeoutException ex)
        {
            logger.LogWarning(ex, "Maxio subscription lookup timed out.");
            throw new BillingProviderException("The subscription could not be checked. Please try again.");
        }
        catch (SdkConnectionException ex)
        {
            logger.LogWarning(ex, "Maxio subscription lookup could not be reached.");
            throw new BillingProviderException("The subscription could not be checked. Please try again.");
        }
        catch (AuthSchemeException ex)
        {
            logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
            throw new BillingProviderException("Subscription billing is temporarily unavailable.");
        }
    }

    private async Task<SubscriptionDto?> ReconcileAsync(
        string reference, CancellationToken cancellationToken, BillingClaim claim)
    {
        try
        {
            using var budget = MaxioCallBudget.Create(cancellationToken);
            return await FindSubscriptionByReferenceAsync(reference, budget.Token);
        }
        catch (BillingProviderException)
        {
            claim.MarkUnknown();
            await claims.SaveAsync(claim, cancellationToken);
            return null;
        }
    }

    private async Task<SubscriptionDto> ResultFromClaimAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        if (claim.State == BillingClaim.StateCompleted && claim.MaxioSubscriptionId.HasValue)
            return FromClaim(claim);

        var settled = await claims.WaitForCompletionAsync(claim.Key, cancellationToken);
        if (settled.State == BillingClaim.StateCompleted && settled.MaxioSubscriptionId.HasValue)
            return FromClaim(settled);
        if (settled.State == BillingClaim.StateUnknown)
            throw new BillingProviderException(
                "Subscription enrollment is being processed. Please check your subscriptions shortly.", 502);

        throw new BillingProviderException("The subscription could not be created. Please try again.", 409);
    }

    private static SubscriptionDto FromClaim(BillingClaim claim) => new()
    {
        Id = claim.MaxioSubscriptionId!.Value,
        Reference = claim.Reference,
        State = "active",
        PlanHandle = claim.PlanHandle ?? string.Empty,
        PlanName = claim.PlanName ?? claim.PlanHandle ?? string.Empty,
        PriceInCents = claim.PriceInCents ?? 0,
        Price = (claim.PriceInCents ?? 0) / 100m,
        NextBillingAt = claim.NextBillingAt,
        CustomerId = 0
    };

    private static SubscriptionDto Map(Subscription subscription)
    {
        var cents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0;
        return new SubscriptionDto
        {
            Id = subscription.Id ?? 0,
            Reference = subscription.Reference ?? string.Empty,
            State = subscription.State?.Value ?? string.Empty,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = cents,
            Price = cents / 100m,
            PricePointId = subscription.ProductPricePointId ?? 0,
            PricePointType = subscription.ProductPricePointType?.Value ?? string.Empty,
            NextBillingAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            CustomerId = subscription.Customer?.Id ?? 0
        };
    }
}
