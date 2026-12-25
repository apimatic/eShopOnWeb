using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioApiException = MaxioAdvancedBilling.Core.Exceptions.ApiException;
using MaxioAuthSchemeException = MaxioAdvancedBilling.Core.Exceptions.AuthSchemeException;
using MaxioRawError = MaxioAdvancedBilling.Core.ErrorResponse.RawError;
using MaxioResponseDeserializationException = MaxioAdvancedBilling.Core.Exceptions.ResponseDeserializationException;
using MaxioSdkConnectionException = MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException;
using MaxioSdkException = MaxioAdvancedBilling.Core.Exceptions.SdkException;
using MaxioClient = MaxioAdvancedBilling.MaxioAdvancedBillingClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.DTOs;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int ProductPageSize = 200;
    private const int ProductPageLimit = 10;
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RecoveryBudget = TimeSpan.FromSeconds(8);

    private readonly MaxioClient _client;
    private readonly AppIdentityDbContext _db;
    private readonly MaxioBillingSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioClient client,
        AppIdentityDbContext db,
        MaxioBillingSettings settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _db = db;
        _settings = settings;
        _logger = logger;
    }

    public Task<SubscriptionPlansDto> GetPlansAsync(CancellationToken cancellationToken) =>
        WithDeadlineAsync(GetPlansCoreAsync, cancellationToken);

    public Task<SubscriptionDto> SubscribeAsync(
        string userId,
        string? email,
        string productHandle,
        CancellationToken cancellationToken) =>
        WithDeadlineAsync(ct => SubscribeCoreAsync(userId, email, productHandle, ct), cancellationToken);

    public Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userId, CancellationToken cancellationToken) =>
        WithDeadlineAsync(ct => GetMySubscriptionsCoreAsync(userId, ct), cancellationToken);

    private async Task<SubscriptionPlansDto> GetPlansCoreAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var isTruncated = false;

        for (var page = 1; page <= ProductPageLimit; page++)
        {
            IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse> pageItems;
            try
            {
                pageItems = await _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                        Page = page,
                        PerPage = ProductPageSize,
                        IncludeArchived = false
                    },
                    cancellationToken: cancellationToken);
            }
            catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError> error)
            {
                throw MapCatalogError(error.Error);
            }
            catch (MaxioResponseDeserializationException error) { throw MapDeserializationError(error); }
            catch (MaxioApiException error) { throw MapApiError(error, "catalog_read_failed"); }
            catch (MaxioSdkConnectionException error) { throw MapConnectionError(error, "catalog_read_failed"); }
            catch (MaxioAuthSchemeException error) { throw MapAuthenticationError(error); }

            foreach (var item in pageItems)
            {
                var product = item.Product;
                if (product?.ArchivedAt is not null || string.IsNullOrWhiteSpace(product?.Handle))
                    continue;

                plans.Add(new SubscriptionPlanDto(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard == true));
            }

            if (pageItems.Count < ProductPageSize)
                break;

            if (page == ProductPageLimit)
                isTruncated = true;
        }

        return new SubscriptionPlansDto(plans, isTruncated);
    }

    private async Task<SubscriptionDto> SubscribeCoreAsync(
        string userId,
        string? email,
        string productHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email))
            throw new SubscriptionBillingException(400, "email_required", "The signed-in account needs an email address to subscribe.");

        var catalog = await GetPlansCoreAsync(cancellationToken);
        var selectedPlan = catalog.Plans.FirstOrDefault(plan => string.Equals(plan.Handle, productHandle, StringComparison.Ordinal));
        if (selectedPlan is null)
        {
            if (catalog.IsTruncated)
                throw new SubscriptionBillingException(503, "catalog_incomplete", "The subscription catalog could not be fully checked. Try again shortly.");
            throw new SubscriptionBillingException(404, "plan_not_found", "The selected subscription plan is not available.");
        }

        var paymentCollectionMethod = await GetNonAutomaticCollectionMethodAsync(cancellationToken);

        var claimReference = SubscriptionReference(userId, productHandle);
        var (claim, ownsReservation) = await AcquireSubscriptionClaimAsync(userId, productHandle, claimReference, cancellationToken);
        if (claim.State == "Completed" && claim.SubscriptionId.HasValue)
        {
            var completed = await ReadSubscriptionByReferenceAsync(claim.Reference, cancellationToken);
            if (completed is not null)
                return ToSubscriptionDto(completed, selectedPlan);
            throw new SubscriptionBillingException(502, "subscription_mapping_stale", "The saved subscription could not be found in the billing system.", outcomeUnknown: true);
        }

        if (!ownsReservation)
        {
            var existing = await TryReadSubscriptionForReplayAsync(claim, selectedPlan, cancellationToken);
            if (existing is not null)
                return existing;
            throw ClaimNotSettled(claim.State, "subscription");
        }

        await EnsureCustomerAsync(userId, email, cancellationToken);
        var existingSubscription = await ReadSubscriptionByReferenceAsync(claim.Reference, cancellationToken);
        if (existingSubscription is not null)
        {
            await CompleteSubscriptionClaimAsync(userId, productHandle, existingSubscription, cancellationToken);
            return ToSubscriptionDto(existingSubscription, selectedPlan);
        }

        await SetSubscriptionClaimStateAsync(userId, productHandle, "Creating", cancellationToken);
        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                    {
                        Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
                        {
                            ProductHandle = productHandle,
                            CustomerReference = CustomerReference(userId),
                            Reference = claim.Reference,
                            PaymentCollectionMethod = paymentCollectionMethod
                        }
                    }
                },
                new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 },
                cancellationToken: cancellationToken);

            if (response.Subscription?.Id is not int subscriptionId)
                return await ReconcileSubscriptionWriteAsync(userId, productHandle, claim, selectedPlan, null, cancellationToken);

            await CompleteSubscriptionClaimAsync(userId, productHandle, response.Subscription, cancellationToken);
            _logger.LogInformation("Maxio subscription created for plan {PlanHandle} with reference {Reference}", productHandle, claim.Reference);
            return ToSubscriptionDto(response.Subscription, selectedPlan);
        }
        catch (MaxioSdkConnectionException error)
        {
            return await ReconcileSubscriptionWriteAsync(userId, productHandle, claim, selectedPlan, error, cancellationToken);
        }
        catch (MaxioResponseDeserializationException error) when ((int)error.StatusCode is >= 200 and < 300)
        {
            return await ReconcileSubscriptionWriteAsync(userId, productHandle, claim, selectedPlan, error, cancellationToken);
        }
        catch (MaxioResponseDeserializationException error)
        {
            if (IsKnownNotProcessed(error.StatusCode) || (int)error.StatusCode < 500)
                await HandleRejectedWriteAsync(userId, productHandle, error.StatusCode, cancellationToken);
            else
                return await ReconcileSubscriptionWriteAsync(userId, productHandle, claim, selectedPlan, error, cancellationToken);
            throw MapDeserializationError(error);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> error)
        {
            if (error.Error.TryGetErrorListResponseModel(out _) || error.Error.TryGetRawError(out _))
            {
                if (IsKnownNotProcessed(error.StatusCode))
                {
                    await ReleaseSubscriptionClaimAsync(userId, productHandle, cancellationToken);
                    throw MapApiError(error, "subscription_write_rejected");
                }

                if ((int)error.StatusCode >= 500)
                    return await ReconcileSubscriptionWriteAsync(userId, productHandle, claim, selectedPlan, error, cancellationToken);

                await ReleaseSubscriptionClaimAsync(userId, productHandle, cancellationToken);
                throw MapApiError(error, "subscription_write_rejected");
            }

            throw MapApiError(error, "subscription_write_rejected");
        }
        catch (MaxioAuthSchemeException error)
        {
            await ReleaseSubscriptionClaimAsync(userId, productHandle, cancellationToken);
            throw MapAuthenticationError(error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TryReconcileSubscriptionAfterCancellationAsync(userId, productHandle, claim, cancellationToken);
            throw;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userId, string? email, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var (claim, ownsReservation) = await AcquireCustomerClaimAsync(userId, reference, cancellationToken);
        if (claim.State == "Completed" && claim.CustomerId.HasValue)
            return claim.CustomerId.Value;

        if (!ownsReservation)
        {
            var existing = await TryReadCustomerForReplayAsync(claim, cancellationToken);
            if (existing.HasValue)
                return existing.Value;
            throw ClaimNotSettled(claim.State, "customer");
        }

        try
        {
            var existing = await ReadCustomerByReferenceAsync(reference, cancellationToken);
            if (existing.HasValue)
            {
                await CompleteCustomerClaimAsync(userId, existing.Value, cancellationToken);
                return existing.Value;
            }
        }
        catch
        {
            await ReleaseCustomerClaimAsync(userId, cancellationToken);
            throw;
        }

        await SetCustomerClaimStateAsync(userId, "Creating", cancellationToken);
        try
        {
            var response = await _client.Customers.CreateCustomer(
                new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                    {
                        Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                        {
                            FirstName = "eShop",
                            LastName = "shopper",
                            Email = email!.Trim(),
                            Reference = reference
                        }
                    }
                },
                new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 },
                cancellationToken: cancellationToken);

            if (response.Customer?.Id is not int customerId)
                return await ReconcileCustomerWriteAsync(userId, reference, null, cancellationToken);

            await CompleteCustomerClaimAsync(userId, customerId, cancellationToken);
            _logger.LogInformation("Maxio customer linked with reference {Reference}", reference);
            return customerId;
        }
        catch (MaxioSdkConnectionException error)
        {
            return await ReconcileCustomerWriteAsync(userId, reference, error, cancellationToken);
        }
        catch (MaxioResponseDeserializationException error) when ((int)error.StatusCode is >= 200 and < 300)
        {
            return await ReconcileCustomerWriteAsync(userId, reference, error, cancellationToken);
        }
        catch (MaxioResponseDeserializationException error)
        {
            if (IsKnownNotProcessed(error.StatusCode) || (int)error.StatusCode < 500)
                await HandleRejectedCustomerWriteAsync(userId, error.StatusCode, cancellationToken);
            else
                return await ReconcileCustomerWriteAsync(userId, reference, error, cancellationToken);
            throw MapDeserializationError(error);
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError> error)
        {
            if (error.Error.TryGetCustomerErrorResponseModel(out _) || error.Error.TryGetRawError(out _))
            {
                if (IsKnownNotProcessed(error.StatusCode))
                {
                    await ReleaseCustomerClaimAsync(userId, cancellationToken);
                    throw MapApiError(error, "customer_write_rejected");
                }

                if ((int)error.StatusCode >= 500)
                    return await ReconcileCustomerWriteAsync(userId, reference, error, cancellationToken);

                await ReleaseCustomerClaimAsync(userId, cancellationToken);
                throw MapApiError(error, "customer_write_rejected");
            }

            throw MapApiError(error, "customer_write_rejected");
        }
        catch (MaxioAuthSchemeException error)
        {
            await ReleaseCustomerClaimAsync(userId, cancellationToken);
            throw MapAuthenticationError(error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TryReconcileCustomerAfterCancellationAsync(userId, reference, cancellationToken);
            throw;
        }
    }

    private async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsCoreAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _db.MaxioCustomerLinks.AsNoTracking().SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (customer?.CustomerId is not int customerId)
            return Array.Empty<SubscriptionDto>();

        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            return response
                .Select(item => item.Subscription)
                .Where(subscription => subscription is not null)
                .Select(subscription => ToSubscriptionDto(subscription!, fallbackPlan: null))
                .ToArray();
        }
        catch (MaxioResponseDeserializationException error) { throw MapDeserializationError(error); }
        catch (MaxioApiException error) { throw MapApiError(error, "subscription_list_failed"); }
        catch (MaxioSdkConnectionException error) { throw MapConnectionError(error, "subscription_list_failed"); }
        catch (MaxioAuthSchemeException error) { throw MapAuthenticationError(error); }
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> ReadSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            if (response.Subscription is null)
                throw new SubscriptionBillingException(502, "subscription_lookup_invalid", "The billing service returned an incomplete subscription lookup response.", outcomeUnknown: true);
            return response.Subscription;
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> error)
            when (error.Error.TryGetNoContent(out _))
        {
            return null;
        }
        catch (MaxioResponseDeserializationException error) { throw MapDeserializationError(error); }
        catch (MaxioApiException error) { throw MapApiError(error, "subscription_lookup_failed"); }
        catch (MaxioSdkConnectionException error) { throw MapConnectionError(error, "subscription_lookup_failed"); }
        catch (MaxioAuthSchemeException error) { throw MapAuthenticationError(error); }
    }

    private async Task<MaxioAdvancedBilling.Models.Enums.CollectionMethod> GetNonAutomaticCollectionMethodAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
            return response.Site.RelationshipInvoicingEnabled switch
            {
                true => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                false => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice,
                null => throw new SubscriptionBillingException(502, "billing_architecture_unknown", "The billing site did not identify its payment collection architecture.")
            };
        }
        catch (MaxioResponseDeserializationException error) { throw MapDeserializationError(error); }
        catch (MaxioApiException error) { throw MapApiError(error, "billing_site_read_failed"); }
        catch (MaxioSdkConnectionException error) { throw MapConnectionError(error, "billing_site_read_failed"); }
        catch (MaxioAuthSchemeException error) { throw MapAuthenticationError(error); }
    }

    private async Task<int?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            if (response.Customer?.Id is not int customerId)
                throw new SubscriptionBillingException(502, "customer_lookup_invalid", "The billing service returned an incomplete customer lookup response.", outcomeUnknown: true);
            return customerId;
        }
        catch (MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioRawError> error)
            when (error.Error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (MaxioResponseDeserializationException error) { throw MapDeserializationError(error); }
        catch (MaxioApiException error) { throw MapApiError(error, "customer_lookup_failed"); }
        catch (MaxioSdkConnectionException error) { throw MapConnectionError(error, "customer_lookup_failed"); }
        catch (MaxioAuthSchemeException error) { throw MapAuthenticationError(error); }
    }

    private async Task<SubscriptionDto?> TryReadSubscriptionForReplayAsync(
        MaxioSubscriptionClaim claim,
        SubscriptionPlanDto plan,
        CancellationToken cancellationToken)
    {
        var subscription = await ReadSubscriptionByReferenceAsync(claim.Reference, cancellationToken);
        if (subscription?.Id is not int)
            return null;

        await CompleteSubscriptionClaimAsync(claim.UserId, claim.ProductHandle, subscription, cancellationToken);
        return ToSubscriptionDto(subscription, plan);
    }

    private async Task<int?> TryReadCustomerForReplayAsync(MaxioCustomerLink claim, CancellationToken cancellationToken)
    {
        var customerId = await ReadCustomerByReferenceAsync(claim.Reference, cancellationToken);
        if (customerId is not int id)
            return null;

        await CompleteCustomerClaimAsync(claim.UserId, id, cancellationToken);
        return id;
    }

    private async Task<int> ReconcileCustomerWriteAsync(string userId, string reference, Exception? originalError, CancellationToken cancellationToken)
    {
        var customerId = await ReconcileCustomerReferenceAsync(userId, reference);
        if (customerId.HasValue)
            return customerId.Value;

        await SetCustomerClaimStateAsync(userId, "Unknown", CancellationToken.None);
        throw new SubscriptionBillingException(503, "customer_outcome_unknown", "Customer creation may have completed. Retry shortly to reconcile the billing record.", outcomeUnknown: true, originalError);
    }

    private async Task<int?> ReconcileCustomerReferenceAsync(string userId, string reference)
    {
        using var recovery = new CancellationTokenSource(RecoveryBudget);
        try
        {
            var customerId = await ReadCustomerByReferenceAsync(reference, recovery.Token);
            if (customerId.HasValue)
                await CompleteCustomerClaimAsync(userId, customerId.Value, recovery.Token);
            return customerId;
        }
        catch (Exception error) when (error is SubscriptionBillingException or OperationCanceledException)
        {
            _logger.LogWarning("Maxio customer reference reconciliation was inconclusive for {Reference}", reference);
            return null;
        }
    }

    private async Task<SubscriptionDto> ReconcileSubscriptionWriteAsync(
        string userId,
        string productHandle,
        MaxioSubscriptionClaim claim,
        SubscriptionPlanDto plan,
        Exception? originalError,
        CancellationToken cancellationToken)
    {
        var subscription = await ReconcileSubscriptionReferenceAsync(claim, plan);
        if (subscription is not null)
            return subscription;

        await SetSubscriptionClaimStateAsync(userId, productHandle, "Unknown", CancellationToken.None);
        throw new SubscriptionBillingException(503, "subscription_outcome_unknown", "Subscription creation may have completed. Retry shortly to reconcile the billing record.", outcomeUnknown: true, originalError);
    }

    private async Task<SubscriptionDto?> ReconcileSubscriptionReferenceAsync(MaxioSubscriptionClaim claim, SubscriptionPlanDto plan)
    {
        using var recovery = new CancellationTokenSource(RecoveryBudget);
        try
        {
            var subscription = await ReadSubscriptionByReferenceAsync(claim.Reference, recovery.Token);
            if (subscription?.Id is not int)
                return null;

            await CompleteSubscriptionClaimAsync(claim.UserId, claim.ProductHandle, subscription, recovery.Token);
            return ToSubscriptionDto(subscription, plan);
        }
        catch (Exception error) when (error is SubscriptionBillingException or OperationCanceledException)
        {
            _logger.LogWarning("Maxio subscription reference reconciliation was inconclusive for {Reference}", claim.Reference);
            return null;
        }
    }

    private async Task TryReconcileCustomerAfterCancellationAsync(string userId, string reference, CancellationToken ignoredCancellationToken)
    {
        using var recovery = new CancellationTokenSource(RecoveryBudget);
        try
        {
            var customerId = await ReadCustomerByReferenceAsync(reference, recovery.Token);
            if (customerId.HasValue)
                await CompleteCustomerClaimAsync(userId, customerId.Value, recovery.Token);
            else
                await SetCustomerClaimStateAsync(userId, "Unknown", CancellationToken.None);
        }
        catch (Exception error) when (error is SubscriptionBillingException or OperationCanceledException)
        {
            await SetCustomerClaimStateAsync(userId, "Unknown", CancellationToken.None);
        }
    }

    private async Task TryReconcileSubscriptionAfterCancellationAsync(
        string userId,
        string productHandle,
        MaxioSubscriptionClaim claim,
        CancellationToken ignoredCancellationToken)
    {
        using var recovery = new CancellationTokenSource(RecoveryBudget);
        try
        {
            var subscription = await ReadSubscriptionByReferenceAsync(claim.Reference, recovery.Token);
            if (subscription?.Id is not null)
                await CompleteSubscriptionClaimAsync(userId, productHandle, subscription, recovery.Token);
            else
                await SetSubscriptionClaimStateAsync(userId, productHandle, "Unknown", CancellationToken.None);
        }
        catch (Exception error) when (error is SubscriptionBillingException or OperationCanceledException)
        {
            await SetSubscriptionClaimStateAsync(userId, productHandle, "Unknown", CancellationToken.None);
        }
    }

    private async Task<(MaxioCustomerLink Claim, bool OwnsReservation)> AcquireCustomerClaimAsync(
        string userId,
        string reference,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var current = await _db.MaxioCustomerLinks.AsNoTracking().SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (current is null)
        {
            var claim = new MaxioCustomerLink
            {
                UserId = userId,
                Reference = reference,
                State = "Reserved",
                LeaseExpiresAt = now + ClaimLease,
                Version = 1
            };
            _db.MaxioCustomerLinks.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return (claim, true);
            }
            catch (Exception error) when (error is DbUpdateException or ArgumentException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                current = await _db.MaxioCustomerLinks.AsNoTracking().SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
                if (current is null)
                    throw;
            }
        }

        if (current.State == "Reserved" && current.LeaseExpiresAt <= now)
        {
            var tracked = await _db.MaxioCustomerLinks.SingleAsync(link => link.UserId == userId, cancellationToken);
            tracked.LeaseExpiresAt = now + ClaimLease;
            tracked.Version++;
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return (tracked, true);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(tracked).State = EntityState.Detached;
                current = await _db.MaxioCustomerLinks.AsNoTracking().SingleAsync(link => link.UserId == userId, cancellationToken);
            }
        }

        return (current, false);
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool OwnsReservation)> AcquireSubscriptionClaimAsync(
        string userId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var current = await _db.MaxioSubscriptionClaims.AsNoTracking().SingleOrDefaultAsync(
            claim => claim.UserId == userId && claim.ProductHandle == productHandle,
            cancellationToken);
        if (current is null)
        {
            var claim = new MaxioSubscriptionClaim
            {
                UserId = userId,
                ProductHandle = productHandle,
                Reference = reference,
                State = "Reserved",
                LeaseExpiresAt = now + ClaimLease,
                Version = 1
            };
            _db.MaxioSubscriptionClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return (claim, true);
            }
            catch (Exception error) when (error is DbUpdateException or ArgumentException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                current = await _db.MaxioSubscriptionClaims.AsNoTracking().SingleOrDefaultAsync(
                    item => item.UserId == userId && item.ProductHandle == productHandle,
                    cancellationToken);
                if (current is null)
                    throw;
            }
        }

        if (current.State == "Reserved" && current.LeaseExpiresAt <= now)
        {
            var tracked = await _db.MaxioSubscriptionClaims.SingleAsync(
                claim => claim.UserId == userId && claim.ProductHandle == productHandle,
                cancellationToken);
            tracked.LeaseExpiresAt = now + ClaimLease;
            tracked.Version++;
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return (tracked, true);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(tracked).State = EntityState.Detached;
                current = await _db.MaxioSubscriptionClaims.AsNoTracking().SingleAsync(
                    claim => claim.UserId == userId && claim.ProductHandle == productHandle,
                    cancellationToken);
            }
        }

        return (current, false);
    }

    private async Task CompleteCustomerClaimAsync(string userId, int customerId, CancellationToken cancellationToken)
    {
        var claim = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (claim is null)
            throw new SubscriptionBillingException(503, "customer_claim_missing", "The local customer link could not be recorded.", outcomeUnknown: true);
        claim.CustomerId = customerId;
        claim.State = "Completed";
        claim.Version++;
        claim.LeaseExpiresAt = DateTimeOffset.MaxValue;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task CompleteSubscriptionClaimAsync(
        string userId,
        string productHandle,
        MaxioAdvancedBilling.Models.Subscription subscription,
        CancellationToken cancellationToken)
    {
        var claim = await _db.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            item => item.UserId == userId && item.ProductHandle == productHandle,
            cancellationToken);
        if (claim is null)
            throw new SubscriptionBillingException(503, "subscription_claim_missing", "The local subscription claim could not be recorded.", outcomeUnknown: true);
        claim.SubscriptionId = subscription.Id;
        claim.State = "Completed";
        claim.Version++;
        claim.LeaseExpiresAt = DateTimeOffset.MaxValue;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task SetCustomerClaimStateAsync(string userId, string state, CancellationToken cancellationToken)
    {
        var claim = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (claim is null)
            return;
        claim.State = state;
        claim.Version++;
        claim.LeaseExpiresAt = state == "Reserved" ? DateTimeOffset.UtcNow + ClaimLease : DateTimeOffset.MaxValue;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task SetSubscriptionClaimStateAsync(string userId, string productHandle, string state, CancellationToken cancellationToken)
    {
        var claim = await _db.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            item => item.UserId == userId && item.ProductHandle == productHandle,
            cancellationToken);
        if (claim is null)
            return;
        claim.State = state;
        claim.Version++;
        claim.LeaseExpiresAt = state == "Reserved" ? DateTimeOffset.UtcNow + ClaimLease : DateTimeOffset.MaxValue;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseCustomerClaimAsync(string userId, CancellationToken cancellationToken)
    {
        var claim = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(link => link.UserId == userId, cancellationToken);
        if (claim is null)
            return;
        _db.MaxioCustomerLinks.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseSubscriptionClaimAsync(string userId, string productHandle, CancellationToken cancellationToken)
    {
        var claim = await _db.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            item => item.UserId == userId && item.ProductHandle == productHandle,
            cancellationToken);
        if (claim is null)
            return;
        _db.MaxioSubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task HandleRejectedCustomerWriteAsync(string userId, HttpStatusCode status, CancellationToken cancellationToken)
    {
        if (IsKnownNotProcessed(status) || (int)status < 500)
            await ReleaseCustomerClaimAsync(userId, cancellationToken);
        else
            await SetCustomerClaimStateAsync(userId, "Unknown", cancellationToken);
    }

    private async Task HandleRejectedWriteAsync(string userId, string productHandle, HttpStatusCode status, CancellationToken cancellationToken)
    {
        if (IsKnownNotProcessed(status) || (int)status < 500)
            await ReleaseSubscriptionClaimAsync(userId, productHandle, cancellationToken);
        else
            await SetSubscriptionClaimStateAsync(userId, productHandle, "Unknown", cancellationToken);
    }

    private async Task<T> WithDeadlineAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken callerCancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        deadline.CancelAfter(OperationBudget);
        try
        {
            return await operation(deadline.Token);
        }
        catch (OperationCanceledException error) when (!callerCancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(504, "billing_timeout", "The billing request exceeded its time limit. Its outcome will be reconciled before another enrollment is accepted.", outcomeUnknown: true, error);
        }
    }

    private static SubscriptionDto ToSubscriptionDto(
        MaxioAdvancedBilling.Models.Subscription subscription,
        SubscriptionPlanDto? fallbackPlan)
    {
        var product = subscription.Product;
        var planHandle = product?.Handle ?? fallbackPlan?.Handle ?? "unknown";
        var planName = product?.Name ?? fallbackPlan?.Name ?? planHandle;
        return new SubscriptionDto(
            planHandle,
            planName,
            subscription.ProductPriceInCents ?? product?.PriceInCents ?? fallbackPlan?.PriceInCents,
            subscription.Currency,
            subscription.State?.Value,
            subscription.NextAssessmentAt);
    }

    private static string CustomerReference(string userId) => "eshop-user-" + StableHash(userId);

    private static string SubscriptionReference(string userId, string productHandle) =>
        "eshop-sub-" + StableHash(userId + "\0" + productHandle);

    private static string StableHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsKnownNotProcessed(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or (HttpStatusCode)425 or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;

    private static SubscriptionBillingException ClaimNotSettled(string state, string resource) =>
        state == "Unknown" || state == "Creating"
            ? new SubscriptionBillingException(503, $"{resource}_outcome_unknown", $"The billing system is still reconciling this {resource} request. Retry shortly.", outcomeUnknown: true)
            : new SubscriptionBillingException(409, $"{resource}_in_progress", $"A {resource} request is already in progress. Retry shortly.");

    private static SubscriptionBillingException MapCatalogError(MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError error)
    {
        if (error.TryGetString(out _) || error.TryGetRawError(out _))
            return new SubscriptionBillingException(502, "catalog_read_failed", "The subscription catalog could not be read.");
        return new SubscriptionBillingException(502, "catalog_read_failed", "The subscription catalog could not be read.");
    }

    private static SubscriptionBillingException MapApiError(MaxioApiException error, string code)
    {
        var status = (int)error.StatusCode;
        if (status is 401 or 403)
            return new SubscriptionBillingException(502, "billing_authentication_failed", "The billing service credentials were rejected.", innerException: error);
        if (status == 429)
            return new SubscriptionBillingException(503, "billing_rate_limited", "The billing service is temporarily rate limited.", innerException: error);
        if (status >= 500)
            return new SubscriptionBillingException(502, code, "The billing service could not complete the request.", outcomeUnknown: true, innerException: error);
        return new SubscriptionBillingException(status, code, "The billing service rejected the request.", innerException: error);
    }

    private static SubscriptionBillingException MapDeserializationError(MaxioResponseDeserializationException error)
    {
        var status = (int)error.StatusCode;
        if (status is >= 200 and < 300)
            return new SubscriptionBillingException(502, "billing_response_invalid", "The billing service returned a response that could not be processed.", outcomeUnknown: true, innerException: error);
        if (status is 401 or 403)
            return new SubscriptionBillingException(502, "billing_authentication_failed", "The billing service credentials were rejected.", innerException: error);
        if (status == 429)
            return new SubscriptionBillingException(503, "billing_rate_limited", "The billing service is temporarily rate limited.", innerException: error);
        if (status >= 500)
            return new SubscriptionBillingException(502, "billing_response_invalid", "The billing service returned an unreadable response.", outcomeUnknown: true, innerException: error);
        return new SubscriptionBillingException(status, "billing_response_invalid", "The billing service rejected the request with an unreadable response.", innerException: error);
    }

    private static SubscriptionBillingException MapConnectionError(MaxioSdkConnectionException error, string code) =>
        new(502, code, "The billing service could not be reached.", outcomeUnknown: true, error);

    private static SubscriptionBillingException MapAuthenticationError(MaxioAuthSchemeException error) =>
        new(502, "billing_authentication_failed", "The billing service credentials are not configured correctly.", innerException: error);
}
