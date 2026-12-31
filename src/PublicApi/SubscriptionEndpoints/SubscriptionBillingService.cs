using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService
{
    private const int ProductPageSize = 200;
    private const int MaxProductPages = 20;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(55);
    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromMinutes(1);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IMemoryCache _cache;
    private readonly MaxioBillingOptions _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient maxio,
        AppIdentityDbContext db,
        UserManager<ApplicationUser> userManager,
        IMemoryCache cache,
        IOptions<MaxioBillingOptions> settings,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _userManager = userManager;
        _cache = cache;
        _settings = settings.Value;
        _logger = logger;
    }

    public Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken) =>
        RunBoundedAsync(token => GetPlansCoreAsync(token), cancellationToken, writeMayBeUnknown: false);

    public Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userName,
        string? requestedPlanHandle,
        CancellationToken cancellationToken) =>
        RunBoundedAsync(
            token => SubscribeCoreAsync(userName, requestedPlanHandle, token),
            cancellationToken,
            writeMayBeUnknown: true);

    public Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        string userName,
        CancellationToken cancellationToken) =>
        RunBoundedAsync(
            token => GetMySubscriptionsCoreAsync(userName, token),
            cancellationToken,
            writeMayBeUnknown: false);

    private async Task<T> RunBoundedAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken requestCancellation,
        bool writeMayBeUnknown)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        deadline.CancelAfter(CallBudget);

        try
        {
            return await operation(deadline.Token);
        }
        catch (OperationCanceledException ex) when (!requestCancellation.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio operation exceeded its overall deadline; writeMayBeUnknown={WriteMayBeUnknown}", writeMayBeUnknown);
            throw new SubscriptionBillingException(
                StatusCodes.Status503ServiceUnavailable,
                "Maxio billing timed out",
                writeMayBeUnknown
                    ? "The subscription outcome is being reconciled. Retry the same request later."
                    : "Maxio billing did not respond in time. Try again shortly.",
                outcomeUnknown: writeMayBeUnknown,
                innerException: ex);
        }
    }

    private async Task<SubscriptionPlansResponse> GetPlansCoreAsync(CancellationToken cancellationToken)
    {
        var catalog = await GetCatalogAsync(cancellationToken);
        var plans = catalog.Products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .OrderByDescending(product => product.PriceInCents ?? long.MinValue)
            .ThenBy(product => product.Handle, StringComparer.Ordinal)
            .Select((product, index) => new SubscriptionPlanDto(
                product.Handle!,
                string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name,
                product.Description,
                product.PriceInCents,
                product.Interval,
                product.IntervalUnit?.Value,
                !catalog.HasMore && index == 0))
            .ToArray();

        return new SubscriptionPlansResponse(plans, catalog.HasMore);
    }

    private async Task<SubscriptionEnrollmentResult> SubscribeCoreAsync(
        string userName,
        string? requestedPlanHandle,
        CancellationToken cancellationToken)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (user is null || string.IsNullOrWhiteSpace(user.Id))
            throw new SubscriptionBillingException(401, "Authentication required", "The authenticated eShop user could not be resolved.");

        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionBillingException(400, "Email required", "The eShop account needs an email address before it can subscribe.");

        var catalog = await GetCatalogAsync(cancellationToken);
        var selectedPlan = SelectPlan(catalog, requestedPlanHandle);
        var customerId = await EnsureCustomerAsync(user, cancellationToken);
        var reference = SubscriptionReference(user.Id);
        _logger.LogInformation("Subscription requested for user {UserCorrelation}", UserCorrelation(user.Id));

        var existingEnrollment = await _db.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(enrollment => enrollment.UserId == user.Id, cancellationToken);
        if (existingEnrollment is not null)
        {
            if (!string.Equals(existingEnrollment.ProductHandle, selectedPlan.Handle, StringComparison.Ordinal))
            {
                throw new SubscriptionBillingException(
                    StatusCodes.Status409Conflict,
                    "Subscription already exists",
                    "This account already has a subscription enrollment. Plan changes are not available through this endpoint.");
            }

            var existingSubscription = await ReconcileSubscriptionAsync(existingEnrollment, cancellationToken);
            return new SubscriptionEnrollmentResult(false, ProjectSubscription(existingSubscription));
        }

        var providerSubscription = await TryFindSubscriptionByReferenceAsync(reference, cancellationToken);
        if (providerSubscription is not null)
        {
            EnsureSubscriptionPlan(providerSubscription, selectedPlan.Handle!);
            var recovered = new MaxioSubscriptionEnrollment
            {
                UserId = user.Id,
                ProductHandle = selectedPlan.Handle!,
                Reference = reference,
                MaxioSubscriptionId = providerSubscription.Id,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            await InsertOrReconcileEnrollmentAsync(recovered, cancellationToken);
            return new SubscriptionEnrollmentResult(false, ProjectSubscription(providerSubscription));
        }

        var claim = new MaxioSubscriptionEnrollment
        {
            UserId = user.Id,
            ProductHandle = selectedPlan.Handle!,
            Reference = reference,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        _db.MaxioSubscriptionEnrollments.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var winner = await _db.MaxioSubscriptionEnrollments
                .SingleOrDefaultAsync(enrollment => enrollment.UserId == user.Id, cancellationToken);
            if (winner is null)
                throw new SubscriptionBillingException(503, "Subscription claim unavailable", "The subscription request could not be claimed safely.", innerException: ex);
            if (!string.Equals(winner.ProductHandle, selectedPlan.Handle, StringComparison.Ordinal))
                throw new SubscriptionBillingException(409, "Subscription already exists", "This account already has a subscription enrollment.");

            var winnerSubscription = await ReconcileSubscriptionAsync(winner, cancellationToken);
            return new SubscriptionEnrollmentResult(false, ProjectSubscription(winnerSubscription));
        }

        try
        {
            var response = await _maxio.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = selectedPlan.Handle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice
                        }
                    }
                },
                new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (response.Subscription?.Id is int createdId)
            {
                claim.MaxioSubscriptionId = createdId;
                EnsureSubscriptionPlan(response.Subscription, claim.ProductHandle);
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException ex)
                {
                    throw UnknownOutcome("Maxio created the subscription, but its local mapping could not be saved. Retry to reconcile it.", ex);
                }
                return new SubscriptionEnrollmentResult(true, ProjectSubscription(response.Subscription));
            }

            var resolved = await ReconcileSubscriptionAsync(claim, cancellationToken);
            return new SubscriptionEnrollmentResult(false, ProjectSubscription(resolved));
        }
        catch (ApiException<CreateSubscriptionError> ex) when (IsDefiniteRejection(ex.StatusCode))
        {
            await ReleaseEnrollmentClaimAsync(claim, cancellationToken);
            throw MapProviderFailure(ex.StatusCode, "Maxio rejected the selected subscription.", ex);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var resolved = await ReconcileSubscriptionAfterWriteAsync(claim, cancellationToken, ex);
            return new SubscriptionEnrollmentResult(false, ProjectSubscription(resolved));
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsDefiniteRejection(ex.StatusCode))
            {
                await ReleaseEnrollmentClaimAsync(claim, cancellationToken);
                throw MapProviderFailure(ex.StatusCode, "Maxio rejected the selected subscription.", ex);
            }

            var resolved = await ReconcileSubscriptionAfterWriteAsync(claim, cancellationToken, ex);
            return new SubscriptionEnrollmentResult(false, ProjectSubscription(resolved));
        }
        catch (SdkTimeoutException ex)
        {
            var resolved = await ReconcileSubscriptionAfterWriteAsync(claim, cancellationToken, ex);
            return new SubscriptionEnrollmentResult(false, ProjectSubscription(resolved));
        }
        catch (SdkConnectionException ex)
        {
            var resolved = await ReconcileSubscriptionAfterWriteAsync(claim, cancellationToken, ex);
            return new SubscriptionEnrollmentResult(false, ProjectSubscription(resolved));
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseEnrollmentClaimAsync(claim, cancellationToken);
            throw new SubscriptionBillingException(502, "Maxio credentials unavailable", "Maxio billing is temporarily unavailable.", innerException: ex);
        }
    }

    private async Task<MySubscriptionsResponse> GetMySubscriptionsCoreAsync(string userName, CancellationToken cancellationToken)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (user is null || string.IsNullOrWhiteSpace(user.Id))
            throw new SubscriptionBillingException(401, "Authentication required", "The authenticated eShop user could not be resolved.");

        var customerId = await ResolveCustomerForReadAsync(user.Id, cancellationToken);
        if (customerId is null)
            return new MySubscriptionsResponse(Array.Empty<SubscriptionDto>());

        var wrappers = await ReadAsync(
            "ListCustomerSubscriptions",
            () => _maxio.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: cancellationToken));

        var subscriptions = wrappers
            .Where(wrapper => wrapper?.Subscription is not null)
            .Select(wrapper => ProjectSubscription(wrapper!.Subscription!))
            .ToList();

        var enrollment = await _db.MaxioSubscriptionEnrollments
            .SingleOrDefaultAsync(item => item.UserId == user.Id, cancellationToken);
        if (enrollment is not null)
        {
            var referenced = await TryFindSubscriptionByReferenceAsync(enrollment.Reference, cancellationToken);
            if (referenced is not null)
            {
                enrollment.MaxioSubscriptionId = referenced.Id;
                await _db.SaveChangesAsync(cancellationToken);
                if (subscriptions.All(subscription => subscription.SubscriptionId != referenced.Id))
                    subscriptions.Add(ProjectSubscription(referenced));
            }
            else if (enrollment.MaxioSubscriptionId is null)
            {
                throw UnknownOutcome("The subscription outcome is still being reconciled. Retry later.");
            }
        }

        return new MySubscriptionsResponse(subscriptions.OrderByDescending(item => item.NextBillingAt).ToArray());
    }

    private async Task<CatalogSnapshot> GetCatalogAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-subscription-plans:{_settings.ProductFamilyHandle}";
        if (_cache.TryGetValue(cacheKey, out CatalogSnapshot? cached) && cached is not null)
            return cached;

        var products = new List<Product>();
        var hasMore = false;
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var currentPage = await ReadAsync(
                "ListProductsForProductFamily",
                () => _maxio.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = ProductPageSize
                    },
                    cancellationToken: cancellationToken));

            products.AddRange(currentPage.Where(item => item?.Product is not null).Select(item => item.Product));
            if (currentPage.Count < ProductPageSize)
                break;

            if (page == MaxProductPages)
                hasMore = true;
        }

        var snapshot = new CatalogSnapshot(products, hasMore);
        _cache.Set(cacheKey, snapshot, PlanCacheDuration);
        return snapshot;
    }

    private static Product SelectPlan(CatalogSnapshot catalog, string? requestedPlanHandle)
    {
        var plans = catalog.Products.Where(product => !string.IsNullOrWhiteSpace(product.Handle)).ToArray();
        if (!string.IsNullOrWhiteSpace(requestedPlanHandle))
        {
            var requested = requestedPlanHandle.Trim();
            var match = plans.SingleOrDefault(product => string.Equals(product.Handle, requested, StringComparison.Ordinal));
            if (match is not null)
                return match;

            if (catalog.HasMore)
                throw new SubscriptionBillingException(503, "Plan list incomplete", "Maxio's plan list was capped. Try again or select a plan shown by the plans endpoint.");

            throw new SubscriptionBillingException(404, "Plan not found", "The selected plan is not available for subscription.");
        }

        if (catalog.HasMore)
            throw new SubscriptionBillingException(503, "Plan list incomplete", "Maxio's plan list was capped, so a default plan cannot be selected safely.");

        return plans
            .OrderByDescending(product => product.PriceInCents ?? long.MinValue)
            .ThenBy(product => product.Handle, StringComparer.Ordinal)
            .FirstOrDefault()
            ?? throw new SubscriptionBillingException(503, "No plans available", "There are no subscription plans in the configured Maxio product family.");
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user.Id);
        var link = await _db.MaxioCustomerLinks
            .SingleOrDefaultAsync(item => item.UserId == user.Id, cancellationToken);
        if (link?.MaxioCustomerId is int existingId)
            return existingId;

        var remoteCustomer = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
        if (remoteCustomer?.Id is int remoteId)
            return await InsertOrReconcileCustomerLinkAsync(user.Id, reference, remoteId, link, cancellationToken);

        if (link is not null)
            throw UnknownOutcome("The customer creation outcome is still being reconciled. Retry later.");

        var claim = new MaxioCustomerLink
        {
            UserId = user.Id,
            Reference = reference,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        _db.MaxioCustomerLinks.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var winner = await _db.MaxioCustomerLinks
                .SingleOrDefaultAsync(item => item.UserId == user.Id, cancellationToken);
            if (winner?.MaxioCustomerId is int winnerId)
                return winnerId;
            if (winner is not null)
            {
                var reconciled = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
                if (reconciled?.Id is int reconciledId)
                    return await InsertOrReconcileCustomerLinkAsync(user.Id, reference, reconciledId, winner, cancellationToken);
            }

            throw UnknownOutcome("The customer creation outcome is still being reconciled. Retry later.", ex);
        }

        try
        {
            var response = await _maxio.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShop",
                            LastName = "Customer",
                            Email = user.Email!,
                            Reference = reference
                        }
                    }
                },
                new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (response.Customer.Id is int createdId)
            {
                claim.MaxioCustomerId = createdId;
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException ex)
                {
                    throw UnknownOutcome("Maxio created the customer, but its local mapping could not be saved. Retry to reconcile it.", ex);
                }
                return createdId;
            }

            return await ReconcileCustomerAfterWriteAsync(claim, cancellationToken, null);
        }
        catch (ApiException<CreateCustomerError> ex) when (IsDefiniteRejection(ex.StatusCode))
        {
            await ReleaseCustomerClaimAsync(claim, cancellationToken);
            throw MapProviderFailure(ex.StatusCode, "Maxio rejected the eShop customer details.", ex);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            return await ReconcileCustomerAfterWriteAsync(claim, cancellationToken, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsDefiniteRejection(ex.StatusCode))
            {
                await ReleaseCustomerClaimAsync(claim, cancellationToken);
                throw MapProviderFailure(ex.StatusCode, "Maxio rejected the eShop customer details.", ex);
            }

            return await ReconcileCustomerAfterWriteAsync(claim, cancellationToken, ex);
        }
        catch (SdkTimeoutException ex)
        {
            return await ReconcileCustomerAfterWriteAsync(claim, cancellationToken, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileCustomerAfterWriteAsync(claim, cancellationToken, ex);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerClaimAsync(claim, cancellationToken);
            throw new SubscriptionBillingException(502, "Maxio credentials unavailable", "Maxio billing is temporarily unavailable.", innerException: ex);
        }
    }

    private async Task<int?> ResolveCustomerForReadAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var link = await _db.MaxioCustomerLinks
            .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        if (link?.MaxioCustomerId is int knownId)
            return knownId;

        var remote = await TryReadCustomerByReferenceAsync(reference, cancellationToken);
        if (remote?.Id is int remoteId)
            return await InsertOrReconcileCustomerLinkAsync(userId, reference, remoteId, link, cancellationToken);

        if (link is not null)
            throw UnknownOutcome("The customer creation outcome is still being reconciled. Retry later.");

        return null;
    }

    private async Task<int> InsertOrReconcileCustomerLinkAsync(
        string userId,
        string reference,
        int customerId,
        MaxioCustomerLink? link,
        CancellationToken cancellationToken)
    {
        if (link is not null)
        {
            link.MaxioCustomerId = customerId;
            await _db.SaveChangesAsync(cancellationToken);
            return customerId;
        }

        var newLink = new MaxioCustomerLink
        {
            UserId = userId,
            Reference = reference,
            MaxioCustomerId = customerId,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        _db.MaxioCustomerLinks.Add(newLink);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return customerId;
        }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.Entry(newLink).State = EntityState.Detached;
            var winner = await _db.MaxioCustomerLinks
                .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
            if (winner?.MaxioCustomerId is int winnerId)
                return winnerId;
            if (winner is not null)
            {
                winner.MaxioCustomerId = customerId;
                await _db.SaveChangesAsync(cancellationToken);
                return customerId;
            }

            throw UnknownOutcome("The Maxio customer mapping could not be saved safely.", ex);
        }
    }

    private async Task<int> ReconcileCustomerAfterWriteAsync(
        MaxioCustomerLink claim,
        CancellationToken cancellationToken,
        Exception? cause)
    {
        try
        {
            var found = await TryReadCustomerByReferenceAsync(claim.Reference, cancellationToken);
            if (found?.Id is int customerId)
            {
                claim.MaxioCustomerId = customerId;
                await _db.SaveChangesAsync(cancellationToken);
                return customerId;
            }
        }
        catch (SubscriptionBillingException ex)
        {
            _logger.LogWarning(ex, "Maxio customer reference lookup did not settle an ambiguous write");
        }

        throw UnknownOutcome("The customer creation outcome is still being reconciled. Retry later.", cause);
    }

    private async Task<Subscription> ReconcileSubscriptionAsync(
        MaxioSubscriptionEnrollment enrollment,
        CancellationToken cancellationToken)
    {
        var current = await TryFindSubscriptionByReferenceAsync(enrollment.Reference, cancellationToken);
        if (current is null)
            throw UnknownOutcome("The subscription outcome is still being reconciled. Retry later.");

        if (current.Product?.Handle is string handle && !string.Equals(handle, enrollment.ProductHandle, StringComparison.Ordinal))
            throw new SubscriptionBillingException(409, "Subscription reference mismatch", "The Maxio subscription reference points to a different plan.");

        if (current.Id is int id && enrollment.MaxioSubscriptionId != id)
        {
            enrollment.MaxioSubscriptionId = id;
            await _db.SaveChangesAsync(cancellationToken);
        }

        return current;
    }

    private async Task<Subscription> ReconcileSubscriptionAfterWriteAsync(
        MaxioSubscriptionEnrollment claim,
        CancellationToken cancellationToken,
        Exception cause)
    {
        try
        {
            var found = await TryFindSubscriptionByReferenceAsync(claim.Reference, cancellationToken);
            if (found is not null)
            {
                EnsureSubscriptionPlan(found, claim.ProductHandle);
                if (found.Id is int id)
                {
                    claim.MaxioSubscriptionId = id;
                    await _db.SaveChangesAsync(cancellationToken);
                }
                return found;
            }
        }
        catch (SubscriptionBillingException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription reference lookup did not settle an ambiguous write");
        }

        throw UnknownOutcome("The subscription outcome is still being reconciled. Retry later.", cause);
    }

    private async Task<Subscription?> TryFindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await ReadAsync(
                "FindSubscription",
                () => _maxio.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: cancellationToken));
            return response.Subscription
                ?? throw new SubscriptionBillingException(502, "Invalid Maxio response", "Maxio returned a subscription record without its subscription details.");
        }
        catch (SubscriptionBillingException ex) when (ex.StatusCode == StatusCodes.Status404NotFound)
        {
            return null;
        }
    }

    private async Task<Customer?> TryReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await ReadAsync(
                "ReadCustomerByReference",
                () => _maxio.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: cancellationToken));
            return response.Customer;
        }
        catch (SubscriptionBillingException ex) when (ex.StatusCode == StatusCodes.Status404NotFound)
        {
            return null;
        }
    }

    private async Task<T> ReadAsync<T>(string operationName, Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError("Maxio read {Operation} returned an unreadable response with HTTP {StatusCode}", operationName, (int)ex.StatusCode);
            var unknown = (int)ex.StatusCode is >= 200 and < 300;
            throw new SubscriptionBillingException(
                unknown ? 502 : MapStatusCode(ex.StatusCode),
                "Invalid Maxio response",
                "Maxio billing returned a response that could not be processed.",
                outcomeUnknown: unknown,
                innerException: ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio read {Operation} returned HTTP {StatusCode}", operationName, (int)ex.StatusCode);
            throw MapProviderFailure(ex.StatusCode, "Maxio billing could not complete the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio read {Operation} timed out", operationName);
            throw new SubscriptionBillingException(503, "Maxio billing timed out", "Maxio billing did not respond in time. Try again shortly.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio read {Operation} could not connect", operationName);
            throw new SubscriptionBillingException(503, "Maxio billing unavailable", "Maxio billing is temporarily unavailable.", innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials could not be applied for {Operation}", operationName);
            throw new SubscriptionBillingException(502, "Maxio credentials unavailable", "Maxio billing is temporarily unavailable.", innerException: ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio read {Operation} failed", operationName);
            throw new SubscriptionBillingException(502, "Maxio billing unavailable", "Maxio billing could not complete the request.", innerException: ex);
        }
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerLink claim, CancellationToken cancellationToken)
    {
        _db.MaxioCustomerLinks.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseEnrollmentClaimAsync(MaxioSubscriptionEnrollment claim, CancellationToken cancellationToken)
    {
        _db.MaxioSubscriptionEnrollments.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task InsertOrReconcileEnrollmentAsync(
        MaxioSubscriptionEnrollment proposed,
        CancellationToken cancellationToken)
    {
        _db.MaxioSubscriptionEnrollments.Add(proposed);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.Entry(proposed).State = EntityState.Detached;
            var existing = await _db.MaxioSubscriptionEnrollments
                .SingleOrDefaultAsync(item => item.UserId == proposed.UserId, cancellationToken);
            if (existing is null)
                throw UnknownOutcome("The Maxio subscription mapping could not be saved safely.", ex);
            if (!string.Equals(existing.ProductHandle, proposed.ProductHandle, StringComparison.Ordinal))
                throw new SubscriptionBillingException(409, "Subscription already exists", "This account already has a subscription enrollment.");

            if (existing.MaxioSubscriptionId is null && proposed.MaxioSubscriptionId is int proposedId)
            {
                existing.MaxioSubscriptionId = proposedId;
                await _db.SaveChangesAsync(cancellationToken);
            }
        }
    }

    private static SubscriptionDto ProjectSubscription(Subscription subscription)
    {
        if (subscription.Id is not int id)
            throw new SubscriptionBillingException(502, "Invalid Maxio response", "Maxio returned a subscription without an ID.");

        return new SubscriptionDto(
            id,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            subscription.Currency,
            subscription.State?.Value,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static void EnsureSubscriptionPlan(Subscription subscription, string expectedPlanHandle)
    {
        if (subscription.Product?.Handle is string actualPlanHandle &&
            !string.Equals(actualPlanHandle, expectedPlanHandle, StringComparison.Ordinal))
        {
            throw new SubscriptionBillingException(
                StatusCodes.Status409Conflict,
                "Subscription reference mismatch",
                "The Maxio subscription reference points to a different plan.");
        }
    }

    private static SubscriptionBillingException UnknownOutcome(string message, Exception? cause = null) =>
        new(
            StatusCodes.Status503ServiceUnavailable,
            "Subscription outcome unknown",
            message,
            outcomeUnknown: true,
            innerException: cause);

    private static bool IsDefiniteRejection(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is >= 400 and < 500 && code is not (408 or 425 or 429);
    }

    private bool IsClaimConflict(Exception exception) =>
        // EF InMemory throws ArgumentException directly for duplicate keys instead of DbUpdateException.
        exception is DbUpdateException ||
        (_db.Database.IsInMemory() && exception is ArgumentException);

    private static SubscriptionBillingException MapProviderFailure(
        HttpStatusCode statusCode,
        string message,
        Exception exception)
    {
        var mappedStatus = MapStatusCode(statusCode);
        var title = mappedStatus switch
        {
            StatusCodes.Status503ServiceUnavailable => "Maxio billing is temporarily unavailable",
            StatusCodes.Status502BadGateway => "Maxio billing is unavailable",
            _ => "Maxio rejected the request"
        };
        return new SubscriptionBillingException(mappedStatus, title, message, innerException: exception);
    }

    private static int MapStatusCode(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        if (code is 401 or 403 || code >= 500)
            return StatusCodes.Status502BadGateway;
        if (code == 429)
            return StatusCodes.Status503ServiceUnavailable;
        return code is >= 400 and < 500 ? code : StatusCodes.Status502BadGateway;
    }

    private static string CustomerReference(string userId) => $"eshop-user:{userId}";
    private static string SubscriptionReference(string userId) => $"eshop-subscription:{userId}";

    private static string UserCorrelation(string userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userId));
        return Convert.ToHexString(hash.AsSpan(0, 6));
    }

    private sealed record CatalogSnapshot(IReadOnlyList<Product> Products, bool HasMore);
}
