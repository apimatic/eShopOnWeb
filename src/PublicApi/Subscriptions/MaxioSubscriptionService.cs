using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSubscriptionService
{
    private const int ProductsPerPage = 200;
    private const int ProductPageCap = 10;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(60);
    private static readonly RequestOptions ReadRequestOptions = new()
    {
        MaxRetries = 2,
        Timeout = TimeSpan.FromSeconds(10)
    };
    private static readonly RequestOptions SingleAttemptWriteOptions = new()
    {
        MaxRetries = 0,
        Timeout = TimeSpan.FromSeconds(10)
    };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly AppIdentityDbContext _identityDb;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioBillingOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient maxio,
        AppIdentityDbContext identityDb,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioBillingOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _maxio = maxio;
        _identityDb = identityDb;
        _userManager = userManager;
        _options = options.Value;
        _logger = logger;
    }

    public Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken) =>
        RunWithRequestBudgetAsync(cancellationToken, GetPlansCoreAsync);

    private async Task<SubscriptionPlansResponse> GetPlansCoreAsync(CancellationToken cancellationToken)
    {
        var catalog = await LoadCatalogAsync(cancellationToken);
        var plans = catalog.Products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name))
            .Select(product => new SubscriptionPlanDto(
                product.Handle!,
                product.Name!,
                product.PriceInCents,
                product.PriceInCents.HasValue ? product.PriceInCents.Value / 100m : null,
                product.Interval,
                product.IntervalUnit?.Value,
                product.RequireCreditCard != false,
                product.ProductPricePointHandle))
            .ToArray();

        return new SubscriptionPlansResponse(plans, catalog.IsTruncated);
    }

    public Task<SubscribeResult> SubscribeAsync(
        ClaimsPrincipal principal,
        SubscribeToPlanRequest request,
        CancellationToken cancellationToken) =>
        RunWithRequestBudgetAsync(cancellationToken, token => SubscribeCoreAsync(principal, request, token));

    private async Task<SubscribeResult> SubscribeCoreAsync(
        ClaimsPrincipal principal,
        SubscribeToPlanRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            throw new MaxioBillingException(400, "plan_handle_required", "A plan handle is required.");
        }

        if (string.IsNullOrWhiteSpace(request.FirstName) || string.IsNullOrWhiteSpace(request.LastName))
        {
            throw new MaxioBillingException(400, "name_required", "First and last name are required to start a subscription.");
        }

        if (request.FirstName.Length > 255 || request.LastName.Length > 255)
        {
            throw new MaxioBillingException(400, "name_too_long", "First and last name must be 255 characters or fewer.");
        }

        var user = await GetAuthenticatedUserAsync(principal);
        using var userScope = _logger.BeginScope(new Dictionary<string, object?> { ["UserId"] = user.Id });
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new MaxioBillingException(409, "email_required", "The account needs an email address before it can subscribe.");
        }

        var catalog = await LoadCatalogAsync(cancellationToken);
        var product = catalog.Products.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, request.PlanHandle, StringComparison.Ordinal));

        if (product is null)
        {
            if (catalog.IsTruncated)
            {
                throw new MaxioBillingException(503, "plan_catalog_incomplete", "The plan catalog is temporarily incomplete. Please retry shortly.");
            }

            throw new MaxioBillingException(400, "plan_not_available", "That plan is not available for subscription.");
        }

        if (product.RequireCreditCard != false)
        {
            throw new MaxioBillingException(409, "payment_method_required", "This plan requires a payment method, which this subscription flow does not collect.");
        }

        _logger.LogInformation("Starting Maxio subscription request for user {UserId} and plan {PlanHandle}", user.Id, product.Handle);

        var customer = await EnsureCustomerAsync(user, request.FirstName.Trim(), request.LastName.Trim(), cancellationToken);
        if (customer.IsProvisioning)
        {
            return new SubscribeResult(false, true, null);
        }

        return await CreateOrRecoverSubscriptionAsync(user.Id, product, customer.CustomerId, cancellationToken);
    }

    public Task<IReadOnlyList<SubscriptionSummaryDto>> GetMySubscriptionsAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken) =>
        RunWithRequestBudgetAsync(cancellationToken, token => GetMySubscriptionsCoreAsync(principal, token));

    private async Task<IReadOnlyList<SubscriptionSummaryDto>> GetMySubscriptionsCoreAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var user = await GetAuthenticatedUserAsync(principal);
        using var userScope = _logger.BeginScope(new Dictionary<string, object?> { ["UserId"] = user.Id });
        _logger.LogInformation("Processing subscription read for user {UserId}", user.Id);
        var mapping = await _identityDb.MaxioCustomers
            .FirstOrDefaultAsync(candidate =>
                candidate.SiteSubdomain == _options.Subdomain && candidate.ApplicationUserId == user.Id,
                cancellationToken);

        if (mapping is null)
        {
            return Array.Empty<SubscriptionSummaryDto>();
        }

        var customerId = mapping.MaxioCustomerId;
        if (!customerId.HasValue)
        {
            var recovered = await TryFindCustomerByReferenceAsync(mapping.CustomerReference, cancellationToken);
            if (recovered?.Id is null)
            {
                return Array.Empty<SubscriptionSummaryDto>();
            }

            customerId = recovered.Id;
            await SaveCustomerResultAsync(mapping, customerId.Value, CancellationToken.None);
        }

        var response = await ReadProviderAsync(
            () => _maxio.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                ReadRequestOptions,
                cancellationToken),
            "ListCustomerSubscriptions");

        return response
            .Where(item => item?.Subscription is not null)
            .Select(item => ToSummary(item.Subscription!))
            .ToArray();
    }

    public async Task SweepUnknownOutcomesAsync(CancellationToken cancellationToken)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-2);
        var customers = await _identityDb.MaxioCustomers
            .Where(mapping => mapping.Status == MaxioProvisioningStatus.Unknown ||
                              (mapping.Status == MaxioProvisioningStatus.Provisioning && mapping.CreatedAt < cutoff))
            .ToListAsync(cancellationToken);

        foreach (var mapping in customers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var customer = await TryFindCustomerForReconciliationAsync(mapping.CustomerReference, cancellationToken);
            if (customer?.Id is int id)
            {
                mapping.MaxioCustomerId = id;
                mapping.Status = MaxioProvisioningStatus.Completed;
                mapping.UpdatedAt = DateTimeOffset.UtcNow;
                await _identityDb.SaveChangesAsync(cancellationToken);
            }
            else if (mapping.Status == MaxioProvisioningStatus.Provisioning)
            {
                mapping.Status = MaxioProvisioningStatus.Unknown;
                mapping.UpdatedAt = DateTimeOffset.UtcNow;
                await _identityDb.SaveChangesAsync(cancellationToken);
            }
        }

        var subscriptions = await _identityDb.MaxioSubscriptions
            .Where(mapping => mapping.Status == MaxioProvisioningStatus.Unknown ||
                              (mapping.Status == MaxioProvisioningStatus.Provisioning && mapping.CreatedAt < cutoff))
            .ToListAsync(cancellationToken);

        foreach (var mapping in subscriptions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var subscription = await TryFindSubscriptionForReconciliationAsync(mapping.SubscriptionReference, cancellationToken);
            if (subscription?.Id is int id)
            {
                mapping.MaxioSubscriptionId = id;
                mapping.Status = MaxioProvisioningStatus.Completed;
                mapping.UpdatedAt = DateTimeOffset.UtcNow;
                await _identityDb.SaveChangesAsync(cancellationToken);
            }
            else if (mapping.Status == MaxioProvisioningStatus.Provisioning)
            {
                mapping.Status = MaxioProvisioningStatus.Unknown;
                mapping.UpdatedAt = DateTimeOffset.UtcNow;
                await _identityDb.SaveChangesAsync(cancellationToken);
            }
        }
    }

    private async Task<(IReadOnlyList<Product> Products, bool IsTruncated)> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var families = await ReadProviderAsync(
            () => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), ReadRequestOptions, cancellationToken),
            "ListProductFamilies");

        var familyExists = families.Any(family =>
            family?.ProductFamily is not null &&
            string.Equals(family.ProductFamily.Handle, _options.ProductFamilyHandle, StringComparison.Ordinal));

        if (!familyExists)
        {
            throw new MaxioBillingException(503, "product_family_not_found", "The configured Maxio product family was not found.");
        }

        var allProducts = new List<Product>();
        var truncated = false;

        for (var page = 1; page <= ProductPageCap; page++)
        {
            var pageProducts = await ReadProviderAsync(
                () => _maxio.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_options.ProductFamilyHandle}",
                        Page = page,
                        PerPage = ProductsPerPage,
                        IncludeArchived = false
                    },
                    ReadRequestOptions,
                    cancellationToken),
                "ListProductsForProductFamily");

            allProducts.AddRange(pageProducts
                .Where(item => item?.Product is not null)
                .Select(item => item.Product)
                .Where(product => product.ArchivedAt is null));

            if (pageProducts.Count < ProductsPerPage)
            {
                break;
            }

            if (page == ProductPageCap)
            {
                truncated = true;
                _logger.LogWarning("Maxio subscription plan list reached its {PageCap} page cap for the configured family", ProductPageCap);
            }
        }

        return (allProducts, truncated);
    }

    private async Task<(int CustomerId, bool IsProvisioning)> EnsureCustomerAsync(
        ApplicationUser user,
        string firstName,
        string lastName,
        CancellationToken cancellationToken)
    {
        var mapping = new MaxioCustomerMapping
        {
            SiteSubdomain = _options.Subdomain,
            ApplicationUserId = user.Id,
            CustomerReference = user.Id,
            Status = MaxioProvisioningStatus.Provisioning,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        var claimResult = await GetOrCreateCustomerClaimAsync(mapping, cancellationToken);
        mapping = claimResult.Mapping;
        var ownsClaim = claimResult.IsOwner;
        if (!ownsClaim)
        {
            if (mapping.MaxioCustomerId is int existingId && mapping.Status == MaxioProvisioningStatus.Completed)
            {
                return (existingId, false);
            }

            var existingCustomer = await TryFindCustomerByReferenceAsync(mapping.CustomerReference, cancellationToken);
            if (existingCustomer?.Id is int recoveredId)
            {
                await SaveCustomerResultAsync(mapping, recoveredId, CancellationToken.None);
                return (recoveredId, false);
            }

            return (0, true);
        }

        try
        {
            var existingCustomer = await TryFindCustomerByReferenceAsync(mapping.CustomerReference, cancellationToken);
            if (existingCustomer?.Id is int recoveredId)
            {
                await SaveCustomerResultAsync(mapping, recoveredId, CancellationToken.None);
                return (recoveredId, false);
            }
        }
        catch
        {
            await ReleaseCustomerClaimAsync(mapping);
            throw;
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
                            FirstName = firstName,
                            LastName = lastName,
                            Email = user.Email!,
                            Reference = mapping.CustomerReference
                        }
                    }
                },
                SingleAttemptWriteOptions,
                cancellationToken);

            var customerId = response.Customer.Id;
            if (!customerId.HasValue)
            {
                return await ReconcileCustomerWriteAsync(mapping, cancellationToken);
            }

            await SaveCustomerResultAsync(mapping, customerId.Value, CancellationToken.None);
            _logger.LogInformation("Maxio customer provisioning completed for user {UserId}", user.Id);
            return (customerId.Value, false);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            _logger.LogWarning("Maxio customer creation returned status {StatusCode}", ex.StatusCode);
            if (RequiresReconciliation(ex.StatusCode))
            {
                return await ReconcileCustomerWriteAsync(mapping, cancellationToken);
            }

            await ReleaseCustomerClaimAsync(mapping);
            throw MapProviderStatus(ex.StatusCode, "Maxio rejected the customer details.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio customer creation timed out; reconciling by customer reference for user {UserId}", user.Id);
            return await ReconcileCustomerWriteAsync(mapping, cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio customer creation lost its response; reconciling by customer reference for user {UserId}", user.Id);
            return await ReconcileCustomerWriteAsync(mapping, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsDefinitelyRejected(ex.StatusCode))
            {
                await ReleaseCustomerClaimAsync(mapping);
                throw MapProviderStatus(ex.StatusCode, "Maxio rejected the customer details.", ex);
            }

            _logger.LogWarning(ex, "Maxio returned an unreadable customer creation response; reconciling by reference for user {UserId}", user.Id);
            return await ReconcileCustomerWriteAsync(mapping, cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseCustomerClaimAsync(mapping);
            _logger.LogError(ex, "Maxio credentials could not be applied while creating a customer");
            throw new MaxioBillingException(502, "maxio_authentication_failed", "Maxio billing is temporarily unavailable.", ex);
        }
        catch (OperationCanceledException)
        {
            await MarkCustomerUnknownAsync(mapping);
            throw;
        }
    }

    private async Task<SubscribeResult> CreateOrRecoverSubscriptionAsync(
        string userId,
        Product product,
        int customerId,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var mapping = new MaxioSubscriptionMapping
        {
            SiteSubdomain = _options.Subdomain,
            ApplicationUserId = userId,
            ProductHandle = product.Handle!,
            SubscriptionReference = CreateSubscriptionReference(_options.Subdomain, userId, product.Handle!),
            Status = MaxioProvisioningStatus.Provisioning,
            CreatedAt = now,
            UpdatedAt = now
        };

        var claimResult = await GetOrCreateSubscriptionClaimAsync(mapping, cancellationToken);
        mapping = claimResult.Mapping;
        var ownsClaim = claimResult.IsOwner;
        if (!ownsClaim)
        {
            if (mapping.MaxioSubscriptionId is int existingId && mapping.Status == MaxioProvisioningStatus.Completed)
            {
                var existing = await TryFindSubscriptionByReferenceAsync(mapping.SubscriptionReference, cancellationToken);
                if (existing is not null)
                {
                    return new SubscribeResult(false, false, ToSummary(existing));
                }
            }

            var recovered = await TryFindSubscriptionByReferenceAsync(mapping.SubscriptionReference, cancellationToken);
            if (recovered is not null)
            {
                await SaveSubscriptionResultAsync(mapping, recovered.Id, CancellationToken.None);
                return new SubscribeResult(false, false, ToSummary(recovered));
            }

            return new SubscribeResult(false, true, null);
        }

        try
        {
            var found = await TryFindSubscriptionByReferenceAsync(mapping.SubscriptionReference, cancellationToken);
            if (found is not null)
            {
                await SaveSubscriptionResultAsync(mapping, found.Id, CancellationToken.None);
                return new SubscribeResult(false, false, ToSummary(found));
            }
        }
        catch
        {
            await ReleaseSubscriptionClaimAsync(mapping);
            throw;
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
                            ProductHandle = product.Handle,
                            CustomerId = customerId,
                            Reference = mapping.SubscriptionReference,
                            PaymentCollectionMethod = CollectionMethod.Invoice
                        }
                    }
                },
                SingleAttemptWriteOptions,
                cancellationToken);

            var subscription = response.Subscription;
            if (subscription?.Id is null)
            {
                return await ReconcileSubscriptionWriteAsync(mapping, cancellationToken);
            }

            await SaveSubscriptionResultAsync(mapping, subscription.Id, CancellationToken.None);
            _logger.LogInformation("Maxio subscription provisioning completed for user {UserId} and plan {PlanHandle}", userId, product.Handle);
            return new SubscribeResult(true, false, ToSummary(subscription));
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ex.Error.TryGetErrorListResponseModel(out var errorList)
                ? string.Join("; ", errorList.Errors)
                : "No typed validation details were returned.";
            _logger.LogWarning("Maxio subscription creation returned status {StatusCode}: {ValidationErrors}", ex.StatusCode, errors);
            if (RequiresReconciliation(ex.StatusCode))
            {
                return await ReconcileSubscriptionWriteAsync(mapping, cancellationToken);
            }

            await ReleaseSubscriptionClaimAsync(mapping);
            throw MapProviderStatus(ex.StatusCode, "Maxio rejected the subscription request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription creation timed out; reconciling by subscription reference for user {UserId}", userId);
            return await ReconcileSubscriptionWriteAsync(mapping, cancellationToken);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription creation lost its response; reconciling by subscription reference for user {UserId}", userId);
            return await ReconcileSubscriptionWriteAsync(mapping, cancellationToken);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsDefinitelyRejected(ex.StatusCode))
            {
                await ReleaseSubscriptionClaimAsync(mapping);
                throw MapProviderStatus(ex.StatusCode, "Maxio rejected the subscription request.", ex);
            }

            _logger.LogWarning(ex, "Maxio returned an unreadable subscription response; reconciling by reference for user {UserId}", userId);
            return await ReconcileSubscriptionWriteAsync(mapping, cancellationToken);
        }
        catch (AuthSchemeException ex)
        {
            await ReleaseSubscriptionClaimAsync(mapping);
            _logger.LogError(ex, "Maxio credentials could not be applied while creating a subscription");
            throw new MaxioBillingException(502, "maxio_authentication_failed", "Maxio billing is temporarily unavailable.", ex);
        }
        catch (OperationCanceledException)
        {
            await MarkSubscriptionUnknownAsync(mapping);
            throw;
        }
    }

    private async Task<(int CustomerId, bool IsProvisioning)> ReconcileCustomerWriteAsync(
        MaxioCustomerMapping mapping,
        CancellationToken cancellationToken)
    {
        var found = await TryFindCustomerForReconciliationAsync(mapping.CustomerReference, cancellationToken);
        if (found?.Id is int customerId)
        {
            await SaveCustomerResultAsync(mapping, customerId, CancellationToken.None);
            return (customerId, false);
        }

        await MarkCustomerUnknownAsync(mapping);
        throw new MaxioBillingException(503, "customer_creation_pending", "Maxio customer creation is being reconciled. Retry this request shortly.");
    }

    private async Task<SubscribeResult> ReconcileSubscriptionWriteAsync(
        MaxioSubscriptionMapping mapping,
        CancellationToken cancellationToken)
    {
        var found = await TryFindSubscriptionForReconciliationAsync(mapping.SubscriptionReference, cancellationToken);
        if (found is not null)
        {
            await SaveSubscriptionResultAsync(mapping, found.Id, CancellationToken.None);
            return new SubscribeResult(false, false, ToSummary(found));
        }

        await MarkSubscriptionUnknownAsync(mapping);
        throw new MaxioBillingException(503, "subscription_creation_pending", "Maxio subscription creation is being reconciled. Retry this request shortly.");
    }

    private async Task<Customer?> TryFindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await ReadProviderAsync(
                () => _maxio.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, ReadRequestOptions, cancellationToken),
                "ReadCustomerByReference");
            return response.Customer.Id.HasValue ? response.Customer : throw new MaxioBillingException(502, "invalid_customer_response", "Maxio returned a customer without an identifier.");
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer?> TryFindCustomerForReconciliationAsync(string reference, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await TryFindCustomerByReferenceAsync(reference, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio customer reconciliation timed out");
            return null;
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(ex, "Maxio customer reconciliation is still pending with status {StatusCode}", ex.StatusCode);
            return null;
        }
    }

    private async Task<Subscription?> TryFindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await ReadProviderAsync(
                () => _maxio.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, ReadRequestOptions, cancellationToken),
                "FindSubscription");
            return response.Subscription ?? throw new MaxioBillingException(502, "invalid_subscription_response", "Maxio returned a subscription lookup without a subscription.");
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription?> TryFindSubscriptionForReconciliationAsync(string reference, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await TryFindSubscriptionByReferenceAsync(reference, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio subscription reconciliation timed out");
            return null;
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(ex, "Maxio subscription reconciliation is still pending with status {StatusCode}", ex.StatusCode);
            return null;
        }
    }

    private async Task<(MaxioCustomerMapping Mapping, bool IsOwner)> GetOrCreateCustomerClaimAsync(
        MaxioCustomerMapping claim,
        CancellationToken cancellationToken)
    {
        var existing = await _identityDb.MaxioCustomers.FirstOrDefaultAsync(mapping =>
            mapping.SiteSubdomain == claim.SiteSubdomain && mapping.ApplicationUserId == claim.ApplicationUserId,
            cancellationToken);
        if (existing is not null)
        {
            return (existing, false);
        }

        try
        {
            _identityDb.MaxioCustomers.Add(claim);
            await _identityDb.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception ex) when (IsPossibleUniqueKeyConflict(ex))
        {
            _identityDb.ChangeTracker.Clear();
            existing = await _identityDb.MaxioCustomers.FirstOrDefaultAsync(mapping =>
                mapping.SiteSubdomain == claim.SiteSubdomain && mapping.ApplicationUserId == claim.ApplicationUserId,
                cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task<(MaxioSubscriptionMapping Mapping, bool IsOwner)> GetOrCreateSubscriptionClaimAsync(
        MaxioSubscriptionMapping claim,
        CancellationToken cancellationToken)
    {
        var existing = await _identityDb.MaxioSubscriptions.FirstOrDefaultAsync(mapping =>
            mapping.SiteSubdomain == claim.SiteSubdomain &&
            mapping.ApplicationUserId == claim.ApplicationUserId &&
            mapping.ProductHandle == claim.ProductHandle,
            cancellationToken);
        if (existing is not null)
        {
            return (existing, false);
        }

        try
        {
            _identityDb.MaxioSubscriptions.Add(claim);
            await _identityDb.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception ex) when (IsPossibleUniqueKeyConflict(ex))
        {
            _identityDb.ChangeTracker.Clear();
            existing = await _identityDb.MaxioSubscriptions.FirstOrDefaultAsync(mapping =>
                mapping.SiteSubdomain == claim.SiteSubdomain &&
                mapping.ApplicationUserId == claim.ApplicationUserId &&
                mapping.ProductHandle == claim.ProductHandle,
                cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task SaveCustomerResultAsync(MaxioCustomerMapping mapping, int customerId, CancellationToken cancellationToken)
    {
        mapping.MaxioCustomerId = customerId;
        mapping.Status = MaxioProvisioningStatus.Completed;
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task SaveSubscriptionResultAsync(MaxioSubscriptionMapping mapping, int? subscriptionId, CancellationToken cancellationToken)
    {
        mapping.MaxioSubscriptionId = subscriptionId;
        mapping.Status = subscriptionId.HasValue ? MaxioProvisioningStatus.Completed : MaxioProvisioningStatus.Unknown;
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerMapping mapping)
    {
        _identityDb.MaxioCustomers.Remove(mapping);
        await _identityDb.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionMapping mapping)
    {
        _identityDb.MaxioSubscriptions.Remove(mapping);
        await _identityDb.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkCustomerUnknownAsync(MaxioCustomerMapping mapping)
    {
        mapping.Status = MaxioProvisioningStatus.Unknown;
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityDb.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkSubscriptionUnknownAsync(MaxioSubscriptionMapping mapping)
    {
        mapping.Status = MaxioProvisioningStatus.Unknown;
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityDb.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<T> ReadProviderAsync<T>(Func<Task<T>> call, string operation)
    {
        var startedAt = DateTimeOffset.UtcNow;
        try
        {
            var response = await call();
            _logger.LogInformation("Maxio {Operation} completed in {ElapsedMilliseconds} ms", operation, (DateTimeOffset.UtcNow - startedAt).TotalMilliseconds);
            return response;
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} timed out", operation);
            throw new MaxioBillingException(504, "maxio_timeout", "Maxio billing did not respond in time.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable response with status {StatusCode}", operation, ex.StatusCode);
            throw new MaxioBillingException(502, "maxio_invalid_response", "Maxio returned a response the application could not process.", ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} returned status {StatusCode}", operation, ex.StatusCode);
            throw MapProviderStatus(ex.StatusCode, "Maxio billing could not complete the request.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} could not be reached", operation);
            throw new MaxioBillingException(502, "maxio_unavailable", "Maxio billing is temporarily unavailable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials could not be applied for {Operation}", operation);
            throw new MaxioBillingException(502, "maxio_authentication_failed", "Maxio billing is temporarily unavailable.", ex);
        }
    }

    private static async Task<T> RunWithRequestBudgetAsync<T>(
        CancellationToken requestCancellation,
        Func<CancellationToken, Task<T>> action)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        budget.CancelAfter(RequestBudget);

        try
        {
            return await action(budget.Token);
        }
        catch (OperationCanceledException) when (!requestCancellation.IsCancellationRequested)
        {
            throw new MaxioBillingException(504, "maxio_timeout", "Subscription billing did not complete within 60 seconds.");
        }
    }

    private async Task<ApplicationUser> GetAuthenticatedUserAsync(ClaimsPrincipal principal)
    {
        var username = principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new MaxioBillingException(401, "identity_missing", "The authenticated account could not be resolved.");
        }

        var user = await _userManager.FindByNameAsync(username);
        return user ?? throw new MaxioBillingException(401, "identity_missing", "The authenticated account could not be resolved.");
    }

    private static SubscriptionSummaryDto ToSummary(Subscription subscription)
    {
        return new SubscriptionSummaryDto(
            subscription.Id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents,
            subscription.ProductPriceInCents.HasValue ? subscription.ProductPriceInCents.Value / 100m : null,
            subscription.Currency,
            subscription.State?.Value ?? "unknown",
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }

    private static string CreateSubscriptionReference(string siteSubdomain, string userId, string productHandle)
    {
        var input = string.Concat(siteSubdomain, "\n", userId, "\n", productHandle);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return "eshop-" + Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static bool IsPossibleUniqueKeyConflict(Exception exception) =>
        exception is DbUpdateException or InvalidOperationException or ArgumentException;

    private static bool IsDefinitelyRejected(HttpStatusCode statusCode)
    {
        var status = (int)statusCode;
        // These responses can be retried by HTTP clients and may follow provider-side work.
        // Keep the claim and reconcile by reference instead of allowing a duplicate write.
        return status is >= 400 and < 500 && status is not (408 or 425 or 429);
    }

    private static bool RequiresReconciliation(HttpStatusCode statusCode) => !IsDefinitelyRejected(statusCode);

    private static MaxioBillingException MapProviderStatus(
        HttpStatusCode statusCode,
        string safeMessage,
        Exception? innerException = null)
    {
        var status = (int)statusCode;
        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new MaxioBillingException(502, "maxio_authentication_failed", "Maxio billing is temporarily unavailable.", innerException);
        }

        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            return new MaxioBillingException(503, "maxio_rate_limited", "Maxio billing is temporarily busy. Please retry shortly.", innerException);
        }

        if (status is >= 500 or 408 or 425)
        {
            return new MaxioBillingException(502, "maxio_provider_error", "Maxio billing could not complete the request.", innerException);
        }

        return new MaxioBillingException(status, "maxio_request_rejected", safeMessage, innerException);
    }
}
