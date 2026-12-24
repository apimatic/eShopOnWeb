using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public sealed class MaxioSubscriptionService : ISubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IServiceScopeFactory scopeFactory,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    public Task<SubscriptionPlanList> GetPlansAsync(CancellationToken cancellationToken) =>
        Bounded(async token =>
        {
            var (products, isTruncated) = await ListAllProductsAsync(token);
            var plans = products
                .Select(MapPlan)
                .Where(p => p is not null)
                .Select(p => p!)
                .ToList();

            _logger.LogInformation(
                "Loaded {PlanCount} subscription plans (truncated: {IsTruncated}).",
                plans.Count,
                isTruncated);

            return new SubscriptionPlanList(plans, isTruncated);
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(
        string userId,
        string email,
        string? planHandle,
        CancellationToken cancellationToken) =>
        Bounded(async token =>
        {
            var (products, isTruncated) = await ListAllProductsAsync(token);
            if (isTruncated)
            {
                // Never validate a caller-supplied handle against a partial catalog.
                throw new BillingException(
                    BillingFailureKind.ProviderUnavailable,
                    "The plan catalog is too large to validate the selected plan. Please try again later.");
            }

            var plan = SelectPlan(products, planHandle);
            var customerId = await EnsureCustomerAsync(userId, email, token);
            return await EnsureSubscriptionAsync(userId, customerId, plan, token);
        }, cancellationToken);

    public Task<IReadOnlyList<SubscriptionView>> GetSubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken) =>
        Bounded(async token =>
        {
            var customer = await LoadCustomerAsync(userId, token);
            if (customer?.MaxioCustomerId is not int customerId)
            {
                return Array.Empty<SubscriptionView>();
            }

            var subscriptions = await ListCustomerSubscriptionsAsync(customerId, token);
            _logger.LogInformation(
                "Loaded {SubscriptionCount} subscriptions for user {UserId}.",
                subscriptions.Count,
                userId);
            return subscriptions;
        }, cancellationToken);

    private async Task<T> Bounded<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CallBudget);
        try
        {
            return await action(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(
                BillingFailureKind.Timeout,
                "The billing request exceeded its time budget. Please try again.");
        }
    }

    private async Task<(List<Product> Products, bool IsTruncated)> ListAllProductsAsync(
        CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var isTruncated = false;

        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_options.Value.ProductFamilyHandle}",
                        Page = page,
                        PerPage = PerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: cancellationToken);

                foreach (var item in response)
                {
                    if (item.Product is not null)
                    {
                        products.Add(item.Product);
                    }
                }

                if (response.Count < PerPage)
                {
                    break;
                }

                if (page == MaxPages)
                {
                    isTruncated = true;
                }
            }
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            if (ex.Error.TryGetString(out var detail))
            {
                _logger.LogError(
                    "Maxio list-products failed with {StatusCode}: {Detail}",
                    (int)ex.StatusCode,
                    detail);
            }
            else
            {
                _logger.LogError(
                    "Maxio list-products failed with {StatusCode}.",
                    (int)ex.StatusCode);
            }

            throw MapProviderError(ex.StatusCode, "Unable to load subscription plans.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(
                ex,
                "Maxio list-products returned an unreadable body (status {StatusCode}).",
                (int)ex.StatusCode);
            throw new BillingException(
                BillingFailureKind.MalformedResponse,
                "The billing provider returned an unreadable plan catalog.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(
                BillingFailureKind.Timeout,
                "The billing provider did not respond in time.",
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "The billing provider is unreachable.",
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "Billing provider credentials are not available.",
                innerException: ex);
        }

        return (products, isTruncated);
    }

    private SubscriptionPlan SelectPlan(IReadOnlyList<Product> products, string? planHandle)
    {
        var plans = products
            .Where(p => p.ArchivedAt is null)
            .Select(MapPlan)
            .Where(p => p is not null)
            .Select(p => p!)
            .ToList();

        if (plans.Count == 0)
        {
            throw new BillingException(
                BillingFailureKind.PlanNotFound,
                "No subscription plans are available for the configured product family.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            // The catalog has no "default plan" flag. Use the oldest (lowest
            // Maxio id) plan in the configured family; in the seeded catalog
            // this is the Pro plan. Nothing about the catalog is hard-coded.
            return plans
                .OrderBy(p => p.ProductId ?? int.MaxValue)
                .ThenBy(p => p.Handle, StringComparer.Ordinal)
                .First();
        }

        var selected = plans.FirstOrDefault(
            p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (selected is null)
        {
            throw new BillingException(
                BillingFailureKind.PlanNotFound,
                $"Plan '{planHandle}' is not available in the configured product family.");
        }

        return selected;
    }

    private static SubscriptionPlan? MapPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || product.PriceInCents is null)
        {
            return null;
        }

        return new SubscriptionPlan(
            product.Id,
            product.Handle,
            string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
            product.Description,
            product.PriceInCents.Value,
            product.Interval ?? 1,
            product.IntervalUnit?.Value ?? "month",
            product.DefaultProductPricePointId,
            product.RequireCreditCard ?? true);
    }

    private async Task<CollectionMethod?> ResolveCollectionMethodAsync(
        SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        if (plan.RequiresPaymentMethod)
        {
            return null;
        }

        // The catalog marks this plan as not requiring a card. Use the
        // site's invoice-based collection method so the subscription can be
        // created without card capture/3-D Secure.
        var site = await ReadSiteAsync(cancellationToken);
        var method = site.RelationshipInvoicingEnabled == true
            ? CollectionMethod.Remittance
            : CollectionMethod.Invoice;

        _logger.LogInformation(
            "Using {CollectionMethod} collection for plan {PlanHandle} because it does not require a payment method.",
            method.Value,
            plan.Handle);

        return method;
    }

    private async Task<Site> ReadSiteAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
            if (response.Site is null)
            {
                throw new BillingException(
                    BillingFailureKind.MalformedResponse,
                    "The billing provider returned an unreadable site configuration.");
            }

            return response.Site;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogError(
                "Maxio read-site failed with {StatusCode}.",
                (int)ex.StatusCode);
            throw MapProviderError(ex.StatusCode, "Unable to read the billing site configuration.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(
                ex,
                "Maxio read-site returned an unreadable body (status {StatusCode}).",
                (int)ex.StatusCode);
            throw new BillingException(
                BillingFailureKind.MalformedResponse,
                "The billing provider returned an unreadable site configuration.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(
                BillingFailureKind.Timeout,
                "The billing provider did not respond in time.",
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "The billing provider is unreachable.",
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "Billing provider credentials are not available.",
                innerException: ex);
        }
    }

    private async Task<int> EnsureCustomerAsync(
        string userId,
        string email,
        CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(userId);
        var claim = await TryClaimCustomerAsync(userId, reference, cancellationToken);

        if (claim.State == ClaimState.Existing)
        {
            var existing = claim.Entity!;
            if (existing.Status == BillingCustomerStatus.Completed &&
                existing.MaxioCustomerId is int existingId)
            {
                return existingId;
            }

            if (existing.Status == BillingCustomerStatus.Unknown)
            {
                return await ReconcileUnknownCustomerAsync(existing, cancellationToken);
            }

            throw new BillingException(
                BillingFailureKind.InProgress,
                "A subscription request for this account is already in progress. Please retry in a moment.");
        }

        // We own the claim. Look up the stable reference first so a restarted
        // app (which lost its local mapping) does not create a duplicate.
        try
        {
            var existingCustomer = await ReadCustomerByReferenceAsync(reference, cancellationToken);
            if (existingCustomer is not null)
            {
                await CompleteCustomerClaimAsync(userId, existingCustomer.CustomerId, cancellationToken);
                return existingCustomer.CustomerId;
            }
        }
        catch (BillingException)
        {
            await ReleaseCustomerClaimAsync(userId, cancellationToken);
            throw;
        }

        var (firstName, lastName) = DeriveName(email);

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = firstName,
                            LastName = lastName,
                            Email = email,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (response.Customer?.Id is not int customerId)
            {
                throw new BillingException(
                    BillingFailureKind.MalformedResponse,
                    "The billing provider returned an unreadable customer.");
            }

            await CompleteCustomerClaimAsync(userId, customerId, cancellationToken);
            _logger.LogInformation(
                "Created Maxio customer {CustomerId} for user {UserId}.",
                customerId,
                userId);
            return customerId;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity &&
                ex.Error.TryGetCustomerErrorResponseModel(out var errorModel))
            {
                var errors = ExtractCustomerErrors(errorModel);

                var recoveredId = await TryRecoverCustomerAsync(reference, cancellationToken);
                if (recoveredId is int id)
                {
                    await CompleteCustomerClaimAsync(userId, id, cancellationToken);
                    return id;
                }

                await ReleaseCustomerClaimAsync(userId, cancellationToken);
                _logger.LogWarning(
                    "Maxio rejected customer creation with {StatusCode} ({ErrorCount} errors).",
                    (int)ex.StatusCode,
                    errors.Count);
                throw new BillingException(
                    BillingFailureKind.Validation,
                    "The billing provider rejected the customer details.",
                    (int)ex.StatusCode,
                    errors);
            }

            if (IsCallerRejection(ex.StatusCode))
            {
                await ReleaseCustomerClaimAsync(userId, cancellationToken);
                throw MapWriteError(ex.StatusCode, null, "The billing provider rejected the customer.");
            }

            return await ReconcileCustomerAfterUnknownAsync(userId, reference, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                return await ReconcileCustomerAfterUnknownAsync(userId, reference, cancellationToken);
            }

            await ReleaseCustomerClaimAsync(userId, cancellationToken);
            _logger.LogError(
                ex,
                "Maxio create-customer returned an unreadable body (status {StatusCode}).",
                (int)ex.StatusCode);
            throw new BillingException(
                BillingFailureKind.MalformedResponse,
                "The billing provider returned an unreadable response.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (SdkTimeoutException)
        {
            return await ReconcileCustomerAfterUnknownAsync(userId, reference, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            return await ReconcileCustomerAfterUnknownAsync(userId, reference, cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerClaimAsync(userId, cancellationToken);
            _logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "Billing provider credentials are not available.",
                innerException: ex);
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(
        string userId,
        int customerId,
        SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        var reference = BuildSubscriptionReference(userId, plan.Handle);
        var claim = await TryClaimSubscriptionAsync(userId, plan.Handle, reference, cancellationToken);

        if (claim.State == ClaimState.Existing)
        {
            var existing = claim.Entity!;
            if (existing.Status == SubscriptionRecordStatus.Completed)
            {
                return new SubscribeResult(MapRecord(existing), true);
            }

            if (existing.Status == SubscriptionRecordStatus.Unknown)
            {
                var recovered = await ReconcileUnknownSubscriptionAsync(existing, cancellationToken);
                return new SubscribeResult(recovered, true);
            }

            throw new BillingException(
                BillingFailureKind.InProgress,
                "A subscription request for this plan is already in progress. Please retry in a moment.");
        }

        // A previous process may have created the subscription but lost the
        // local claim when its in-memory store was reset. Reconcile first,
        // then resolve how to collect payment without a card on file.
        CollectionMethod? collectionMethod;
        try
        {
            var existingSubscription = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (existingSubscription is not null)
            {
                var existingSnapshot = MapSubscription(existingSubscription, plan, customerId);
                await CompleteSubscriptionClaimAsync(claim.Entity!.Id, customerId, existingSnapshot, cancellationToken);
                return new SubscribeResult(MapSnapshot(existingSnapshot), true);
            }

            collectionMethod = await ResolveCollectionMethodAsync(plan, cancellationToken);
        }
        catch (BillingException)
        {
            await ReleaseSubscriptionClaimAsync(claim.Entity!.Id, cancellationToken);
            throw;
        }

        try
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = collectionMethod
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            var snapshot = MapSubscription(response.Subscription, plan, customerId);
            await CompleteSubscriptionClaimAsync(claim.Entity!.Id, customerId, snapshot, cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for user {UserId} on plan {PlanHandle} (state {State}).",
                snapshot.SubscriptionId,
                userId,
                plan.Handle,
                snapshot.State);

            return new SubscribeResult(MapSnapshot(snapshot), false);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity &&
                ex.Error.TryGetErrorListResponseModel(out var errorModel))
            {
                var errors = errorModel.Errors?.ToList() ?? new List<string>();

                var recovered = await TryRecoverSubscriptionAsync(reference, cancellationToken);
                if (recovered is not null)
                {
                    await CompleteSubscriptionClaimAsync(claim.Entity!.Id, customerId, recovered, cancellationToken);
                    return new SubscribeResult(MapSnapshot(recovered), true);
                }

                await ReleaseSubscriptionClaimAsync(claim.Entity!.Id, cancellationToken);
                _logger.LogWarning(
                    "Maxio rejected subscription creation with {StatusCode}: {Errors}",
                    (int)ex.StatusCode,
                    string.Join("; ", errors));
                throw new BillingException(
                    BillingFailureKind.Validation,
                    "The billing provider rejected the subscription.",
                    (int)ex.StatusCode,
                    errors);
            }

            if (IsCallerRejection(ex.StatusCode))
            {
                await ReleaseSubscriptionClaimAsync(claim.Entity!.Id, cancellationToken);
                throw MapWriteError(ex.StatusCode, null, "The billing provider rejected the subscription.");
            }

            return await ReconcileSubscriptionAfterUnknownAsync(claim.Entity!, customerId, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                return await ReconcileSubscriptionAfterUnknownAsync(claim.Entity!, customerId, cancellationToken);
            }

            await ReleaseSubscriptionClaimAsync(claim.Entity!.Id, cancellationToken);
            _logger.LogError(
                ex,
                "Maxio create-subscription returned an unreadable body (status {StatusCode}).",
                (int)ex.StatusCode);
            throw new BillingException(
                BillingFailureKind.MalformedResponse,
                "The billing provider returned an unreadable response.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (SdkTimeoutException)
        {
            return await ReconcileSubscriptionAfterUnknownAsync(claim.Entity!, customerId, cancellationToken);
        }
        catch (SdkConnectionException)
        {
            return await ReconcileSubscriptionAfterUnknownAsync(claim.Entity!, customerId, cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseSubscriptionClaimAsync(claim.Entity!.Id, cancellationToken);
            _logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "Billing provider credentials are not available.",
                innerException: ex);
        }
    }

    private async Task<MaxioCustomerSnapshot?> ReadCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);

            if (response.Customer?.Id is not int customerId)
            {
                throw new BillingException(
                    BillingFailureKind.MalformedResponse,
                    "The billing provider returned an unreadable customer.");
            }

            return new MaxioCustomerSnapshot(
                customerId,
                response.Customer.Reference ?? reference,
                response.Customer.Email ?? string.Empty,
                response.Customer.FirstName ?? string.Empty,
                response.Customer.LastName ?? string.Empty);
        }
        catch (ApiException<RawError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            _logger.LogError(
                "Maxio read-customer-by-reference failed with {StatusCode}.",
                (int)ex.StatusCode);
            throw MapProviderError(ex.StatusCode, "Unable to look up the billing customer.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(
                ex,
                "Maxio read-customer-by-reference returned an unreadable body (status {StatusCode}).",
                (int)ex.StatusCode);
            throw new BillingException(
                BillingFailureKind.MalformedResponse,
                "The billing provider returned an unreadable customer.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(
                BillingFailureKind.Timeout,
                "The billing provider did not respond in time.",
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "The billing provider is unreachable.",
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "Billing provider credentials are not available.",
                innerException: ex);
        }
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);

            if (response.Subscription is null)
            {
                throw new BillingException(
                    BillingFailureKind.MalformedResponse,
                    "The billing provider returned an unreadable subscription.");
            }

            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.Error.TryGetNoContent(out _))
            {
                return null;
            }

            _logger.LogError(
                "Maxio find-subscription failed with {StatusCode}.",
                (int)ex.StatusCode);
            throw MapProviderError(ex.StatusCode, "Unable to look up the subscription.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(
                ex,
                "Maxio find-subscription returned an unreadable body (status {StatusCode}).",
                (int)ex.StatusCode);
            throw new BillingException(
                BillingFailureKind.MalformedResponse,
                "The billing provider returned an unreadable subscription.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(
                BillingFailureKind.Timeout,
                "The billing provider did not respond in time.",
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "The billing provider is unreachable.",
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "Billing provider credentials are not available.",
                innerException: ex);
        }
    }

    private async Task<IReadOnlyList<SubscriptionView>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: cancellationToken);

            var result = new List<SubscriptionView>();
            foreach (var item in response)
            {
                if (item.Subscription is null)
                {
                    throw new BillingException(
                        BillingFailureKind.MalformedResponse,
                        "The billing provider returned an unreadable subscription list.");
                }

                result.Add(MapSubscriptionView(item.Subscription));
            }

            return result;
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogError(
                "Maxio list-customer-subscriptions failed with {StatusCode}.",
                (int)ex.StatusCode);
            throw MapProviderError(ex.StatusCode, "Unable to load subscriptions.");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(
                ex,
                "Maxio list-customer-subscriptions returned an unreadable body (status {StatusCode}).",
                (int)ex.StatusCode);
            throw new BillingException(
                BillingFailureKind.MalformedResponse,
                "The billing provider returned an unreadable subscription list.",
                (int)ex.StatusCode,
                innerException: ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(
                BillingFailureKind.Timeout,
                "The billing provider did not respond in time.",
                innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "The billing provider is unreachable.",
                innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not configured or could not be applied.");
            throw new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "Billing provider credentials are not available.",
                innerException: ex);
        }
    }

    private async Task<int> ReconcileUnknownCustomerAsync(
        BillingCustomer claim,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await ReadCustomerByReferenceAsync(claim.Reference, cancellationToken);
            if (existing is not null)
            {
                await CompleteCustomerClaimAsync(claim.UserId, existing.CustomerId, cancellationToken);
                return existing.CustomerId;
            }
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not reconcile Maxio customer for user {UserId}.",
                claim.UserId);
        }

        throw new BillingException(
            BillingFailureKind.ProviderUnavailable,
            "The billing customer is still being reconciled. Please retry in a moment.");
    }

    private async Task<int> ReconcileCustomerAfterUnknownAsync(
        string userId,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await ReadCustomerByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                await CompleteCustomerClaimAsync(userId, existing.CustomerId, cancellationToken);
                return existing.CustomerId;
            }
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not settle the ambiguous Maxio customer create for user {UserId}.",
                userId);
        }

        await MarkCustomerUnknownAsync(userId, cancellationToken);
        throw new BillingException(
            BillingFailureKind.ProviderUnavailable,
            "We could not confirm whether the billing customer was created. The request will be reconciled before any new write.");
    }

    private async Task<MaxioSubscriptionSnapshot?> TryRecoverSubscriptionAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
            return subscription is null ? null : MapSubscription(subscription, null, 0);
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private async Task<int?> TryRecoverCustomerAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var customer = await ReadCustomerByReferenceAsync(reference, cancellationToken);
            return customer?.CustomerId;
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private async Task<SubscribeResult> ReconcileSubscriptionAfterUnknownAsync(
        SubscriptionRecord claim,
        int customerId,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await FindSubscriptionByReferenceAsync(claim.Reference, cancellationToken);
            if (subscription is not null)
            {
                var snapshot = MapSubscription(subscription, null, customerId);
                await CompleteSubscriptionClaimAsync(claim.Id, customerId, snapshot, cancellationToken);
                return new SubscribeResult(MapSnapshot(snapshot), false);
            }
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not settle the ambiguous Maxio subscription create for user {UserId}.",
                claim.UserId);
        }

        await MarkSubscriptionUnknownAsync(claim.Id, cancellationToken);
        throw new BillingException(
            BillingFailureKind.ProviderUnavailable,
            "We could not confirm whether the subscription was created. The request will be reconciled before any new write.");
    }

    private async Task<SubscriptionView> ReconcileUnknownSubscriptionAsync(
        SubscriptionRecord claim,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await FindSubscriptionByReferenceAsync(claim.Reference, cancellationToken);
            if (subscription is not null)
            {
                var snapshot = MapSubscription(subscription, null, claim.MaxioCustomerId ?? 0);
                await CompleteSubscriptionClaimAsync(
                    claim.Id,
                    claim.MaxioCustomerId ?? 0,
                    snapshot,
                    cancellationToken);
                return MapSnapshot(snapshot);
            }
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not reconcile Maxio subscription for user {UserId}.",
                claim.UserId);
        }

        throw new BillingException(
            BillingFailureKind.ProviderUnavailable,
            "The subscription is still being reconciled. Please retry in a moment.");
    }

    private static MaxioSubscriptionSnapshot MapSubscription(
        Subscription? subscription,
        SubscriptionPlan? plan,
        int customerId)
    {
        if (subscription?.Id is not int subscriptionId)
        {
            throw new BillingException(
                BillingFailureKind.MalformedResponse,
                "The billing provider returned an unreadable subscription.");
        }

        var handle = subscription.Product?.Handle ?? plan?.Handle ?? string.Empty;
        var name = subscription.Product?.Name ?? plan?.Name ?? handle;
        var price = subscription.ProductPriceInCents
                    ?? subscription.Product?.PriceInCents
                    ?? plan?.PriceInCents
                    ?? 0;
        var state = subscription.State?.Value ?? "unknown";

        return new MaxioSubscriptionSnapshot(
            subscriptionId,
            subscription.Reference ?? string.Empty,
            handle,
            name,
            price,
            subscription.Currency,
            state,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.ActivatedAt,
            subscription.ExpiresAt);
    }

    private static SubscriptionView MapSubscriptionView(Subscription subscription)
    {
        if (subscription.Id is not int subscriptionId)
        {
            throw new BillingException(
                BillingFailureKind.MalformedResponse,
                "The billing provider returned an unreadable subscription.");
        }

        return new SubscriptionView(
            subscriptionId,
            subscription.Reference ?? string.Empty,
            subscription.Product?.Handle ?? string.Empty,
            subscription.Product?.Name ?? string.Empty,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            subscription.Currency,
            subscription.State?.Value ?? "unknown",
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.ActivatedAt,
            subscription.ExpiresAt);
    }

    private static SubscriptionView MapSnapshot(MaxioSubscriptionSnapshot snapshot) =>
        new(
            snapshot.SubscriptionId,
            snapshot.Reference,
            snapshot.PlanHandle,
            snapshot.PlanName,
            snapshot.PriceInCents,
            snapshot.Currency,
            snapshot.State,
            snapshot.NextBillingDateUtc,
            snapshot.NextAssessmentAtUtc,
            snapshot.ActivatedAtUtc,
            snapshot.ExpiresAtUtc);

    private static SubscriptionView MapRecord(SubscriptionRecord record) =>
        new(
            record.MaxioSubscriptionId,
            record.Reference,
            record.PlanHandle,
            record.PlanName,
            record.PriceInCents,
            record.Currency,
            record.State,
            record.NextBillingDateUtc,
            record.NextAssessmentAtUtc,
            record.ActivatedAtUtc,
            record.ExpiresAtUtc);

    private static IReadOnlyList<string> ExtractCustomerErrors(CustomerErrorResponseModel? errorModel)
    {
        var errors = errorModel?.Errors;
        if (errors is null)
        {
            return Array.Empty<string>();
        }

        if (errors.TryGetListOfString(out var list))
        {
            return list.ToList();
        }

        if (errors.TryGetCustomerError(out var customerError))
        {
            return string.IsNullOrWhiteSpace(customerError.Customer)
                ? Array.Empty<string>()
                : new[] { customerError.Customer };
        }

        if (errors.TryGetUnknown(out var raw))
        {
            return raw.ValueKind == JsonValueKind.String
                ? new[] { raw.GetString() ?? "Invalid customer." }
                : new[] { "Invalid customer." };
        }

        return Array.Empty<string>();
    }

    private static bool IsCallerRejection(HttpStatusCode statusCode) =>
        (int)statusCode is >= 400 and < 500 &&
        statusCode != HttpStatusCode.RequestTimeout &&
        statusCode != (HttpStatusCode)425 &&
        statusCode != HttpStatusCode.TooManyRequests;

    private static BillingException MapProviderError(HttpStatusCode statusCode, string message)
    {
        var code = (int)statusCode;
        return code switch
        {
            401 or 403 => new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "The billing provider rejected the application credentials.",
                code),
            429 => new BillingException(
                BillingFailureKind.ProviderUnavailable,
                "The billing provider is temporarily rate limiting requests.",
                code),
            _ => new BillingException(BillingFailureKind.ProviderUnavailable, message, code)
        };
    }

    private static BillingException MapWriteError(
        HttpStatusCode statusCode,
        IReadOnlyList<string>? errors,
        string message)
    {
        var code = (int)statusCode;
        if (code is 401 or 403 or 429)
        {
            return MapProviderError(statusCode, message);
        }

        if (code is >= 400 and < 500)
        {
            return new BillingException(BillingFailureKind.Validation, message, code, errors);
        }

        return new BillingException(BillingFailureKind.ProviderUnavailable, message, code, errors);
    }

    private static (string FirstName, string LastName) DeriveName(string email)
    {
        var localPart = email.Split('@')[0];
        var parts = localPart.Split(
            new[] { '.', '_', '-', '+' },
            StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? CleanNamePart(parts[0]) : "Customer";
        var lastName = parts.Length > 1
            ? CleanNamePart(string.Concat(parts.Skip(1)))
            : "Customer";

        return (Truncate(firstName, 100), Truncate(lastName, 100));
    }

    private static string CleanNamePart(string value)
    {
        var letters = new string(value.Where(char.IsLetterOrDigit).ToArray());
        if (letters.Length == 0)
        {
            return "Customer";
        }

        return char.ToUpperInvariant(letters[0]) + letters[1..];
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static string BuildCustomerReference(string userId) =>
        $"eshop-customer-{userId}";

    private static string BuildSubscriptionReference(string userId, string planHandle) =>
        $"eshop-subscription-{userId}-{planHandle.Trim().ToLowerInvariant()}";

    private async Task<(ClaimState State, BillingCustomer? Entity)> TryClaimCustomerAsync(
        string userId,
        string reference,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        // Fast path for repeat calls: a completed claim is returned without
        // forcing an expected duplicate-key exception. The insert below is
        // still the atomic guard for concurrent callers that both see null.
        var existingClaim = await db.BillingCustomers
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (existingClaim is not null)
        {
            return (ClaimState.Existing, existingClaim);
        }

        var claim = new BillingCustomer(userId, reference);
        db.BillingCustomers.Add(claim);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return (ClaimState.Acquired, claim);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            db.ChangeTracker.Clear();
            var existing = await db.BillingCustomers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);

            if (existing is not null)
            {
                return (ClaimState.Existing, existing);
            }

            throw;
        }
    }

    private async Task<BillingCustomer?> LoadCustomerAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.BillingCustomers
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
    }

    private async Task CompleteCustomerClaimAsync(
        string userId,
        int customerId,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.BillingCustomers.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.Complete(customerId);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseCustomerClaimAsync(string userId, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.BillingCustomers.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (claim is null)
        {
            return;
        }

        db.BillingCustomers.Remove(claim);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task MarkCustomerUnknownAsync(string userId, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.BillingCustomers.FirstOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.MarkUnknown();
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<(ClaimState State, SubscriptionRecord? Entity)> TryClaimSubscriptionAsync(
        string userId,
        string planHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();

        var id = SubscriptionRecord.BuildId(userId, planHandle);
        var existingClaim = await db.SubscriptionRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (existingClaim is not null)
        {
            return (ClaimState.Existing, existingClaim);
        }

        var claim = new SubscriptionRecord(userId, planHandle, reference);
        db.SubscriptionRecords.Add(claim);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return (ClaimState.Acquired, claim);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            db.ChangeTracker.Clear();
            var existing = await db.SubscriptionRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

            if (existing is not null)
            {
                return (ClaimState.Existing, existing);
            }

            throw;
        }
    }

    private async Task CompleteSubscriptionClaimAsync(
        string claimId,
        int customerId,
        MaxioSubscriptionSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.SubscriptionRecords.FirstOrDefaultAsync(s => s.Id == claimId, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.Complete(
            snapshot.SubscriptionId,
            customerId,
            snapshot.PlanName,
            snapshot.PriceInCents,
            snapshot.Currency,
            snapshot.State,
            snapshot.NextBillingDateUtc,
            snapshot.NextAssessmentAtUtc,
            snapshot.ActivatedAtUtc,
            snapshot.ExpiresAtUtc);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseSubscriptionClaimAsync(
        string claimId,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.SubscriptionRecords.FirstOrDefaultAsync(s => s.Id == claimId, cancellationToken);
        if (claim is null)
        {
            return;
        }

        db.SubscriptionRecords.Remove(claim);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task MarkSubscriptionUnknownAsync(
        string claimId,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.SubscriptionRecords.FirstOrDefaultAsync(s => s.Id == claimId, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.MarkUnknown();
        await db.SaveChangesAsync(cancellationToken);
    }

    private enum ClaimState
    {
        Acquired,
        Existing
    }
}