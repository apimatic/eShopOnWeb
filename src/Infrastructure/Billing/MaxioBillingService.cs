using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioBillingService : ISubscriptionBillingService
{
    private const int ProductPageSize = 200;
    private const int MaxProductPages = 10;

    private readonly CatalogContext _dbContext;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioCallExecutor _executor;
    private readonly MaxioCustomerProvisioner _customerProvisioner;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        CatalogContext dbContext,
        MaxioAdvancedBillingClient client,
        MaxioCallExecutor executor,
        MaxioCustomerProvisioner customerProvisioner,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingService> logger)
    {
        _dbContext = dbContext;
        _client = client;
        _executor = executor;
        _customerProvisioner = customerProvisioner;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlanListResult> GetPlansAsync(
        CancellationToken cancellationToken = default)
    {
        var plansByHandle = new Dictionary<string, SubscriptionPlan>(StringComparer.OrdinalIgnoreCase);
        var truncated = false;
        int? nextPage = null;

        for (var page = 1; page <= MaxProductPages; page++)
        {
            var products = await ListProductsPageAsync(page, cancellationToken);
            foreach (var envelope in products)
            {
                var product = envelope.Product;
                if (!IsUsablePlan(product))
                {
                    continue;
                }

                plansByHandle.TryAdd(
                    product.Handle!,
                    new SubscriptionPlan(
                        product.Handle!,
                        product.Name!,
                        product.Description,
                        product.PriceInCents!.Value,
                        product.Interval!.Value,
                        product.IntervalUnit!.Value,
                        RequiresPaymentMethod: false));
            }

            if (products.Count < ProductPageSize)
            {
                break;
            }

            if (page == MaxProductPages)
            {
                truncated = true;
                nextPage = page + 1;
                _logger.LogWarning(
                    "Maxio product-family {ProductFamilyHandle} exceeded the {MaxPages}-page plan-read cap.",
                    _options.ProductFamilyHandle,
                    MaxProductPages);
            }
        }

        var plans = plansByHandle.Values
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new SubscriptionPlanListResult(plans, truncated, nextPage);
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        BillingUserContext user,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new InvalidSubscriptionPlanException("A plan handle is required.");
        }

        var catalog = await GetPlansAsync(cancellationToken);
        if (catalog.Truncated)
        {
            throw new SubscriptionPlanCatalogUnavailableException(
                "The subscription plan catalog is too large to validate safely. Try again later.");
        }

        var plan = catalog.Plans.FirstOrDefault(
            candidate => string.Equals(candidate.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new InvalidSubscriptionPlanException(
                "The requested plan is not available for subscription.");
        }

        var customer = await _customerProvisioner.EnsureCustomerAsync(user, cancellationToken);
        if (customer.Status == CustomerAccessStatus.InFlight)
        {
            return PendingResult(
                plan,
                SubscriptionReference(user.UserId, plan.Handle),
                SubscriptionEnrollmentStatus.InFlight,
                "Customer provisioning is still in progress. Retry shortly.");
        }

        if (customer.Status != CustomerAccessStatus.Ready || !customer.CustomerId.HasValue)
        {
            return PendingResult(
                plan,
                SubscriptionReference(user.UserId, plan.Handle),
                SubscriptionEnrollmentStatus.Pending,
                "The billing customer is being confirmed. Retry shortly.");
        }

        return await CreateOrSettleSubscriptionAsync(
            user,
            plan,
            customer.CustomerId.Value,
            cancellationToken);
    }

    public async Task<CustomerSubscriptionListResult> GetMySubscriptionsAsync(
        BillingUserContext user,
        CancellationToken cancellationToken = default)
    {
        var links = await _dbContext.MaxioSubscriptionLinks
            .Where(link => link.UserId == user.UserId)
            .ToListAsync(cancellationToken);

        var customer = await _customerProvisioner.FindCustomerForReadAsync(user, cancellationToken);
        var pendingCount = 0;

        foreach (var link in links.Where(link =>
                     link.Status != BillingClaimStatus.Ready || !link.MaxioSubscriptionId.HasValue))
        {
            Subscription? subscription;
            try
            {
                subscription = await FindSubscriptionByReferenceAsync(link.Reference, cancellationToken);
            }
            catch (BillingUnknownOutcomeException)
            {
                pendingCount++;
                continue;
            }

            if (subscription?.Id is int)
            {
                SettleLink(link, subscription, customer.CustomerId);
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            else
            {
                pendingCount++;
            }
        }

        if (customer.Status != CustomerAccessStatus.Ready || !customer.CustomerId.HasValue)
        {
            return new CustomerSubscriptionListResult(
                Array.Empty<CustomerSubscription>(),
                pendingCount,
                0);
        }

        IReadOnlyList<SubscriptionResponse> providerSubscriptions;
        try
        {
            providerSubscriptions = await ListCustomerSubscriptionsAsync(
                customer.CustomerId.Value,
                cancellationToken);
        }
        catch (BillingProviderException exception) when (exception.ProviderStatusCode == (int)HttpStatusCode.NotFound)
        {
            var refreshed = await _customerProvisioner.FindCustomerForReadAsync(
                user,
                cancellationToken,
                forceRefresh: true);

            if (refreshed.Status == CustomerAccessStatus.Ready &&
                refreshed.CustomerId is int refreshedCustomerId &&
                refreshedCustomerId != customer.CustomerId.Value)
            {
                providerSubscriptions = await ListCustomerSubscriptionsAsync(
                    refreshedCustomerId,
                    cancellationToken);
            }
            else if (refreshed.Status is CustomerAccessStatus.NotFound or CustomerAccessStatus.Pending)
            {
                return new CustomerSubscriptionListResult(
                    Array.Empty<CustomerSubscription>(),
                    pendingCount,
                    0);
            }
            else
            {
                throw;
            }
        }

        var subscriptionsById = new Dictionary<int, CustomerSubscription>();
        var skippedCount = 0;
        foreach (var envelope in providerSubscriptions)
        {
            var subscription = envelope.Subscription;
            if (subscription?.Id is not int subscriptionId)
            {
                skippedCount++;
                continue;
            }

            subscriptionsById.TryAdd(subscriptionId, MaxioSubscriptionMapper.Map(subscription));
        }

        if (skippedCount > 0)
        {
            _logger.LogWarning(
                "Skipped {SkippedCount} malformed Maxio subscription envelopes for eShopOnWeb user {UserId}.",
                skippedCount,
                user.UserId);
        }

        var providerReferences = subscriptionsById.Values
            .Select(subscription => subscription.Reference)
            .ToHashSet(StringComparer.Ordinal);
        pendingCount = links.Count(link =>
            (link.Status != BillingClaimStatus.Ready || !link.MaxioSubscriptionId.HasValue) &&
            !providerReferences.Contains(link.Reference));

        return new CustomerSubscriptionListResult(
            subscriptionsById.Values
                .OrderByDescending(subscription => subscription.NextBillingDate)
                .ToList(),
            pendingCount,
            skippedCount);
    }

    private async Task<IReadOnlyList<ProductResponse>> ListProductsPageAsync(
        int page,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _executor.ExecuteAsync(
                "ListProductsForProductFamily",
                token => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_options.ProductFamilyHandle}",
                        Page = page,
                        PerPage = ProductPageSize,
                        IncludeArchived = false
                    },
                    cancellationToken: token),
                cancellationToken);
        }
        catch (ApiException<ListProductsForProductFamilyError> exception)
        {
            throw MaxioErrorMapper.FromApiException(
                exception,
                "The subscription plan catalog could not be read.");
        }
    }

    private async Task<SubscriptionEnrollmentResult> CreateOrSettleSubscriptionAsync(
        BillingUserContext user,
        SubscriptionPlan plan,
        int customerId,
        CancellationToken cancellationToken)
    {
        var reference = SubscriptionReference(user.UserId, plan.Handle);
        var now = DateTimeOffset.UtcNow;
        var link = await _dbContext.MaxioSubscriptionLinks
            .SingleOrDefaultAsync(x => x.ClaimKey == reference, cancellationToken);

        if (link is null)
        {
            link = new MaxioSubscriptionLink
            {
                ClaimKey = reference,
                UserId = user.UserId,
                PlanHandle = plan.Handle,
                Reference = reference,
                MaxioCustomerId = customerId,
                Status = BillingClaimStatus.Pending,
                PlanName = plan.Name,
                PriceInCents = plan.PriceInCents,
                Interval = plan.Interval,
                IntervalUnit = plan.IntervalUnit,
                ClaimedUtc = now,
                CreatedUtc = now,
                UpdatedUtc = now
            };
            _dbContext.MaxioSubscriptionLinks.Add(link);

            try
            {
                // The primary-key insert is the duplicate claim for user + plan.
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                _dbContext.Entry(link).State = EntityState.Detached;
                link = await _dbContext.MaxioSubscriptionLinks
                    .SingleOrDefaultAsync(x => x.ClaimKey == reference, cancellationToken);

                if (link is null)
                {
                    throw;
                }

                var existing = await TryResolveExistingClaimAsync(user, plan, link, cancellationToken);
                if (existing is not null)
                {
                    return existing;
                }
            }
        }
        else
        {
            var existing = await TryResolveExistingClaimAsync(user, plan, link, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }
        }

        if (link.Status != BillingClaimStatus.Pending)
        {
            link.Status = BillingClaimStatus.Pending;
            link.ClaimedUtc = DateTimeOffset.UtcNow;
            link.UpdatedUtc = DateTimeOffset.UtcNow;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        // Provider-side backstop for a claim lost to a restart or another instance.
        Subscription? alreadyAtProvider;
        try
        {
            alreadyAtProvider = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
        }
        catch (BillingUnknownOutcomeException)
        {
            await MarkSubscriptionUnknownAsync(link, cancellationToken);
            return PendingResult(
                plan,
                link.Reference,
                SubscriptionEnrollmentStatus.Pending,
                "The subscription outcome is being confirmed. Retry shortly.");
        }
        catch (BillingProviderException)
        {
            await MarkSubscriptionUnknownAsync(link, cancellationToken);
            throw;
        }

        if (alreadyAtProvider?.Id is int)
        {
            SettleLink(link, alreadyAtProvider, customerId);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return ResultFromLink(SubscriptionEnrollmentStatus.Existing, link);
        }

        return await CreateSubscriptionAtProviderAsync(user, plan, customerId, link, cancellationToken);
    }

    private async Task<SubscriptionEnrollmentResult?> TryResolveExistingClaimAsync(
        BillingUserContext user,
        SubscriptionPlan plan,
        MaxioSubscriptionLink link,
        CancellationToken cancellationToken)
    {
        if (link.Status == BillingClaimStatus.Ready && link.MaxioSubscriptionId.HasValue)
        {
            return ResultFromLink(SubscriptionEnrollmentStatus.Existing, link);
        }

        Subscription? existing;
        try
        {
            existing = await FindSubscriptionByReferenceAsync(link.Reference, cancellationToken);
        }
        catch (BillingUnknownOutcomeException)
        {
            await MarkSubscriptionUnknownAsync(link, cancellationToken);
            return PendingResult(
                plan,
                link.Reference,
                SubscriptionEnrollmentStatus.Pending,
                "The subscription outcome is being confirmed. Retry shortly.");
        }
        catch (BillingProviderException)
        {
            await MarkSubscriptionUnknownAsync(link, cancellationToken);
            throw;
        }

        if (existing?.Id is int)
        {
            SettleLink(link, existing, link.MaxioCustomerId);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return ResultFromLink(SubscriptionEnrollmentStatus.Existing, link);
        }

        if (link.Status == BillingClaimStatus.Unknown)
        {
            return PendingResult(
                plan,
                link.Reference,
                SubscriptionEnrollmentStatus.Pending,
                "The subscription outcome is still being confirmed. Retry shortly.");
        }

        if (link.Status == BillingClaimStatus.Pending &&
            !MaxioClaimPolicy.IsStale(link.ClaimedUtc, DateTimeOffset.UtcNow))
        {
            return PendingResult(
                plan,
                link.Reference,
                SubscriptionEnrollmentStatus.InFlight,
                "A subscription request for this plan is already in progress. Retry shortly.");
        }

        // The previous attempt is stale; take over the claim before writing.
        link.Status = BillingClaimStatus.Pending;
        link.ClaimedUtc = DateTimeOffset.UtcNow;
        link.UpdatedUtc = DateTimeOffset.UtcNow;
        await _dbContext.SaveChangesAsync(cancellationToken);
        return null;
    }

    private async Task<SubscriptionEnrollmentResult> CreateSubscriptionAtProviderAsync(
        BillingUserContext user,
        SubscriptionPlan plan,
        int customerId,
        MaxioSubscriptionLink link,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await SendCreateSubscriptionAsync(
                plan.Handle,
                customerId,
                link.Reference,
                cancellationToken);

            if (response.Subscription?.Id is int)
            {
                SettleLink(link, response.Subscription, customerId);
                await _dbContext.SaveChangesAsync(cancellationToken);
                _logger.LogInformation(
                    "Created Maxio subscription {SubscriptionId} for eShopOnWeb user {UserId} and plan {PlanHandle}.",
                    response.Subscription.Id,
                    user.UserId,
                    plan.Handle);
                return ResultFromLink(SubscriptionEnrollmentStatus.Created, link);
            }

            return await ReconcileUnknownSubscriptionAsync(user, plan, customerId, link, cancellationToken);
        }
        catch (ApiException<CreateSubscriptionError> exception)
        {
            if (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                Subscription? existing;
                try
                {
                    existing = await FindSubscriptionByReferenceAsync(link.Reference, cancellationToken);
                }
                catch (BillingUnknownOutcomeException)
                {
                    await MarkSubscriptionUnknownAsync(link, cancellationToken);
                    return PendingResult(
                        plan,
                        link.Reference,
                        SubscriptionEnrollmentStatus.Pending,
                        "The subscription outcome is being confirmed. Retry shortly.");
                }
                catch (BillingProviderException)
                {
                    await MarkSubscriptionUnknownAsync(link, cancellationToken);
                    throw;
                }

                if (existing?.Id is int)
                {
                    SettleLink(link, existing, customerId);
                    await _dbContext.SaveChangesAsync(cancellationToken);
                    return ResultFromLink(SubscriptionEnrollmentStatus.Existing, link);
                }

                var validationErrors = ExtractSubscriptionErrors(exception.Error);
                if (IsPaymentCollectionMethodError(validationErrors))
                {
                    // Legacy sites call this `invoice`; Relationship-Invoicing
                    // sites call it `remittance`. Retry the rejected write with
                    // the other non-automatic method, keeping the same reference.
                    try
                    {
                        var fallback = await SendCreateSubscriptionAsync(
                            plan.Handle,
                            customerId,
                            link.Reference,
                            CollectionMethod.Remittance,
                            cancellationToken);

                        if (fallback.Subscription?.Id is int)
                        {
                            SettleLink(link, fallback.Subscription, customerId);
                            await _dbContext.SaveChangesAsync(cancellationToken);
                            return ResultFromLink(SubscriptionEnrollmentStatus.Created, link);
                        }

                        return await ReconcileUnknownSubscriptionAsync(
                            user,
                            plan,
                            customerId,
                            link,
                            cancellationToken);
                    }
                    catch (ApiException<CreateSubscriptionError> fallbackException)
                    {
                        await ReleaseSubscriptionClaimAsync(link, cancellationToken);
                        if (fallbackException.StatusCode == HttpStatusCode.UnprocessableEntity)
                        {
                            throw MaxioErrorMapper.Validation(
                                ExtractSubscriptionErrors(fallbackException.Error));
                        }

                        throw MaxioErrorMapper.FromApiException(
                            fallbackException,
                            "The subscription could not be created.");
                    }
                    catch (Exception fallbackException) when (
                        fallbackException is BillingUnknownOutcomeException or BillingTransportException)
                    {
                        return await ReconcileUnknownSubscriptionAsync(
                            user,
                            plan,
                            customerId,
                            link,
                            cancellationToken);
                    }
                    catch (BillingProviderException)
                    {
                        await MarkSubscriptionUnknownAsync(link, cancellationToken);
                        throw;
                    }
                }

                CustomerAccess refreshedCustomer;
                try
                {
                    refreshedCustomer = await _customerProvisioner.RefreshCustomerForWriteAsync(
                        user,
                        cancellationToken);
                }
                catch
                {
                    await ReleaseSubscriptionClaimAsync(link, cancellationToken);
                    throw;
                }

                if (refreshedCustomer.Status is CustomerAccessStatus.Pending or CustomerAccessStatus.InFlight)
                {
                    await MarkSubscriptionUnknownAsync(link, cancellationToken);
                    return PendingResult(
                        plan,
                        link.Reference,
                        SubscriptionEnrollmentStatus.Pending,
                        "The billing customer is being confirmed. Retry shortly.");
                }

                if (refreshedCustomer.Status == CustomerAccessStatus.Ready &&
                    refreshedCustomer.CustomerId is int refreshedCustomerId &&
                    refreshedCustomerId != customerId)
                {
                    try
                    {
                        var retry = await SendCreateSubscriptionAsync(
                            plan.Handle,
                            refreshedCustomerId,
                            link.Reference,
                            cancellationToken);

                        if (retry.Subscription?.Id is int)
                        {
                            SettleLink(link, retry.Subscription, refreshedCustomerId);
                            await _dbContext.SaveChangesAsync(cancellationToken);
                            return ResultFromLink(SubscriptionEnrollmentStatus.Created, link);
                        }

                        return await ReconcileUnknownSubscriptionAsync(
                            user,
                            plan,
                            refreshedCustomerId,
                            link,
                            cancellationToken);
                    }
                    catch (ApiException<CreateSubscriptionError> retryException)
                    {
                        Subscription? retryExisting;
                        try
                        {
                            retryExisting = await FindSubscriptionByReferenceAsync(
                                link.Reference,
                                cancellationToken);
                        }
                        catch (BillingUnknownOutcomeException)
                        {
                            await MarkSubscriptionUnknownAsync(link, cancellationToken);
                            return PendingResult(
                                plan,
                                link.Reference,
                                SubscriptionEnrollmentStatus.Pending,
                                "The subscription outcome is being confirmed. Retry shortly.");
                        }
                        catch (BillingProviderException)
                        {
                            await MarkSubscriptionUnknownAsync(link, cancellationToken);
                            throw;
                        }

                        if (retryExisting?.Id is int)
                        {
                            SettleLink(link, retryExisting, refreshedCustomerId);
                            await _dbContext.SaveChangesAsync(cancellationToken);
                            return ResultFromLink(SubscriptionEnrollmentStatus.Existing, link);
                        }

                        await ReleaseSubscriptionClaimAsync(link, cancellationToken);
                        if (retryException.StatusCode == HttpStatusCode.UnprocessableEntity)
                        {
                            throw MaxioErrorMapper.Validation(
                                ExtractSubscriptionErrors(retryException.Error));
                        }

                        throw MaxioErrorMapper.FromApiException(
                            retryException,
                            "The subscription could not be created.");
                    }
                    catch (Exception retryException) when (
                        retryException is BillingUnknownOutcomeException or BillingTransportException)
                    {
                        return await ReconcileUnknownSubscriptionAsync(
                            user,
                            plan,
                            refreshedCustomerId,
                            link,
                            cancellationToken);
                    }
                    catch (BillingProviderException)
                    {
                        await MarkSubscriptionUnknownAsync(link, cancellationToken);
                        throw;
                    }
                }

                await ReleaseSubscriptionClaimAsync(link, cancellationToken);
                throw MaxioErrorMapper.Validation(ExtractSubscriptionErrors(exception.Error));
            }

            var reconciled = await FindSubscriptionByReferenceAsync(link.Reference, cancellationToken);
            if (reconciled?.Id is int)
            {
                SettleLink(link, reconciled, customerId);
                await _dbContext.SaveChangesAsync(cancellationToken);
                return ResultFromLink(SubscriptionEnrollmentStatus.Existing, link);
            }

            await ReleaseSubscriptionClaimAsync(link, cancellationToken);
            throw MaxioErrorMapper.FromApiException(
                exception,
                "The subscription could not be created.");
        }
        catch (Exception exception) when (
            exception is BillingUnknownOutcomeException or BillingTransportException)
        {
            return await ReconcileUnknownSubscriptionAsync(
                user,
                plan,
                customerId,
                link,
                cancellationToken);
        }
    }

    private async Task<SubscriptionEnrollmentResult> ReconcileUnknownSubscriptionAsync(
        BillingUserContext user,
        SubscriptionPlan plan,
        int customerId,
        MaxioSubscriptionLink link,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await FindSubscriptionByReferenceAsync(link.Reference, cancellationToken);
            if (existing?.Id is int)
            {
                SettleLink(link, existing, customerId);
                await _dbContext.SaveChangesAsync(cancellationToken);
                return ResultFromLink(SubscriptionEnrollmentStatus.Existing, link);
            }
        }
        catch (BillingProviderException)
        {
            // The outcome is still unknown; a later request will retry the lookup.
        }

        await MarkSubscriptionUnknownAsync(link, cancellationToken);
        _logger.LogWarning(
            "Maxio subscription creation for eShopOnWeb user {UserId} and plan {PlanHandle} has an unknown outcome.",
            user.UserId,
            plan.Handle);

        return PendingResult(
            plan,
            link.Reference,
            SubscriptionEnrollmentStatus.Pending,
            "The subscription outcome is being confirmed. Retry shortly.");
    }

    private Task<SubscriptionResponse> SendCreateSubscriptionAsync(
        string planHandle,
        int customerId,
        string reference,
        CancellationToken cancellationToken)
    {
        return SendCreateSubscriptionAsync(
            planHandle,
            customerId,
            reference,
            CollectionMethod.Invoice,
            cancellationToken);
    }

    private Task<SubscriptionResponse> SendCreateSubscriptionAsync(
        string planHandle,
        int customerId,
        string reference,
        CollectionMethod collectionMethod,
        CancellationToken cancellationToken)
    {
        return _executor.ExecuteAsync(
            "CreateSubscription",
            token => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            // Bill the subscription instead of attempting an
                            // immediate automatic card charge. The configured
                            // plans are documented as not requiring a card.
                            PaymentCollectionMethod = collectionMethod
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                token),
            cancellationToken);
    }

    private static bool IsPaymentCollectionMethodError(IReadOnlyList<string?> errors)
    {
        return errors.Any(error =>
            !string.IsNullOrWhiteSpace(error) &&
            (error.Contains("payment_collection_method", StringComparison.OrdinalIgnoreCase) ||
             error.Contains("payment collection method", StringComparison.OrdinalIgnoreCase)));
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _executor.ExecuteAsync(
                "FindSubscription",
                token => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: token),
                cancellationToken);

            if (response.Subscription is null)
            {
                throw new BillingUnknownOutcomeException(
                    "The billing provider returned an empty subscription lookup.",
                    (int)HttpStatusCode.OK);
            }

            return response.Subscription;
        }
        catch (ApiException<FindSubscriptionError> exception)
        {
            if (exception.Error.TryGetNoContent(out _))
            {
                return null;
            }

            throw MaxioErrorMapper.FromApiException(
                exception,
                "The subscription could not be read.");
        }
    }

    private async Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _executor.ExecuteAsync(
                "ListCustomerSubscriptions",
                token => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: token),
                cancellationToken);
        }
        catch (ApiException<RawError> exception)
        {
            throw MaxioErrorMapper.FromApiException(
                exception,
                "The customer's subscriptions could not be read.");
        }
    }

    private static IReadOnlyList<string?> ExtractSubscriptionErrors(CreateSubscriptionError error)
    {
        if (error.TryGetErrorListResponseModel(out var model))
        {
            return model.Errors;
        }

        return Array.Empty<string?>();
    }

    private static bool IsUsablePlan(Product product)
    {
        return !string.IsNullOrWhiteSpace(product.Handle) &&
               !string.IsNullOrWhiteSpace(product.Name) &&
               product.PriceInCents.HasValue &&
               product.Interval.HasValue &&
               product.IntervalUnit is not null &&
               !product.ArchivedAt.HasValue &&
               product.RequireCreditCard != true;
    }

    private static string SubscriptionReference(string userId, string planHandle) =>
        $"eshop-sub-{userId}-{planHandle}";

    private static void SettleLink(
        MaxioSubscriptionLink link,
        Subscription subscription,
        int? customerId)
    {
        MaxioSubscriptionMapper.ApplySnapshot(link, subscription);
        link.MaxioCustomerId = customerId;
        link.Status = BillingClaimStatus.Ready;
        link.UpdatedUtc = DateTimeOffset.UtcNow;
    }

    private static SubscriptionEnrollmentResult ResultFromLink(
        SubscriptionEnrollmentStatus status,
        MaxioSubscriptionLink link)
    {
        return new SubscriptionEnrollmentResult(
            status,
            link.Reference,
            link.PlanHandle,
            link.PlanName,
            link.PriceInCents,
            link.State,
            link.MaxioSubscriptionId,
            link.NextBillingDate,
            link.NextAssessmentAt);
    }

    private static SubscriptionEnrollmentResult PendingResult(
        SubscriptionPlan plan,
        string reference,
        SubscriptionEnrollmentStatus status,
        string message)
    {
        return new SubscriptionEnrollmentResult(
            status,
            reference,
            plan.Handle,
            plan.Name,
            plan.PriceInCents,
            null,
            null,
            null,
            null,
            message);
    }

    private async Task MarkSubscriptionUnknownAsync(
        MaxioSubscriptionLink link,
        CancellationToken cancellationToken)
    {
        link.Status = BillingClaimStatus.Unknown;
        link.UpdatedUtc = DateTimeOffset.UtcNow;
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseSubscriptionClaimAsync(
        MaxioSubscriptionLink link,
        CancellationToken cancellationToken)
    {
        _dbContext.MaxioSubscriptionLinks.Remove(link);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _dbContext.Entry(link).State = EntityState.Detached;
        }
    }
}
