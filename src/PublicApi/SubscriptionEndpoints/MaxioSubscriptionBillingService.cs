using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSubscriptionBillingService
{
    private const int ProductsPerPage = 200;
    private const int MaximumProductPages = 3;
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReconciliationDeadline = TimeSpan.FromSeconds(8);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _identityDb;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext identityDb,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _identityDb = identityDb;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken);
        var catalog = await LoadCatalogAsync(deadline.Token);
        return new SubscriptionPlansResponse(
            catalog.Products.Select(ToPlan).ToArray(),
            catalog.IsTruncated);
    }

    public async Task<SubscriptionEnrollmentOutcome> SubscribeAsync(
        string userId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken);

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            throw new SubscriptionIdentityException();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionBillingRequestException("The signed-in account must have an email address.");
        }

        var catalog = await LoadCatalogAsync(deadline.Token);
        var plan = catalog.Products.FirstOrDefault(product =>
            string.Equals(product.Handle, planHandle, StringComparison.Ordinal));

        if (plan is null)
        {
            if (catalog.IsTruncated)
            {
                throw new SubscriptionBillingUnavailableException(
                    "The plan catalog is larger than the supported lookup window. No subscription was created.");
            }

            throw new SubscriptionPlanNotFoundException();
        }

        var customer = await EnsureCustomerAsync(userId, user.Email, deadline.Token);
        if (customer is null)
        {
            return SubscriptionEnrollmentOutcome.Pending("Customer setup is being reconciled.", null);
        }

        var reference = BuildReference("subscription", userId, planHandle);
        var claim = await ClaimSubscriptionAsync(userId, planHandle, reference, deadline.Token);

        if (!claim.IsOwner)
        {
            var existing = await ReconcileSubscriptionAsync(claim.Claim, customer.Value.CustomerId, plan, deadline.Token);
            return existing is null
                ? SubscriptionEnrollmentOutcome.Pending("Subscription setup is being reconciled.", null)
                : SubscriptionEnrollmentOutcome.Existing(existing);
        }

        try
        {
            var existing = await FindSubscriptionByReferenceAsync(reference, deadline.Token);
            if (existing?.Id is int existingId)
            {
                await SaveSubscriptionIdAsync(claim.Claim, existingId, deadline.Token);
                var details = await ReadSubscriptionFromCustomerAsync(customer.Value.CustomerId, reference, existingId, plan, deadline.Token);
                return details is null
                    ? SubscriptionEnrollmentOutcome.Pending("Subscription setup is being reconciled.", null)
                    : SubscriptionEnrollmentOutcome.Existing(details);
            }
        }
        catch (SdkException exception)
        {
            LogProviderFailure("find subscription by reference", reference, exception);
            return SubscriptionEnrollmentOutcome.Pending("Subscription setup is being reconciled.", null);
        }

        // Prefer non-card collection modes and use the remaining site mode only if the provider rejects them.
        var collectionMethods = new CollectionMethod?[]
        {
            CollectionMethod.Invoice,
            CollectionMethod.Remittance,
            CollectionMethod.Automatic
        };

        for (var methodIndex = 0; methodIndex < collectionMethods.Length; methodIndex++)
        {
            try
            {
                var response = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerReference = customer.Value.CustomerReference,
                                Reference = reference,
                                PaymentCollectionMethod = collectionMethods[methodIndex]
                            }
                        }
                    },
                    new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 },
                    cancellationToken: deadline.Token);

                var subscription = response.Subscription;
                if (subscription?.Id is int subscriptionId)
                {
                    await SaveSubscriptionIdAsync(claim.Claim, subscriptionId, deadline.Token);
                    return SubscriptionEnrollmentOutcome.Created(ToSubscription(subscription, plan));
                }

                var reconciled = await ReconcileSubscriptionAsync(claim.Claim, customer.Value.CustomerId, plan, deadline.Token);
                return reconciled is null
                    ? SubscriptionEnrollmentOutcome.Pending("Subscription setup is being reconciled.", null)
                    : SubscriptionEnrollmentOutcome.Existing(reconciled);
            }
            catch (SdkException exception)
            {
                if (IsDefiniteProviderRejection(exception))
                {
                    LogProviderFailure("create subscription", reference, exception);

                    if (methodIndex + 1 < collectionMethods.Length && IsPaymentCollectionMethodRejection(exception))
                    {
                        try
                        {
                            var existing = await FindSubscriptionByReferenceAsync(reference, deadline.Token);
                            if (existing is not null)
                            {
                                if (existing.Id is not int existingId)
                                {
                                    return SubscriptionEnrollmentOutcome.Pending("Subscription setup is being reconciled.", null);
                                }

                                await SaveSubscriptionIdAsync(claim.Claim, existingId, deadline.Token);
                                var details = await ReadSubscriptionFromCustomerAsync(
                                    customer.Value.CustomerId,
                                    reference,
                                    existingId,
                                    plan,
                                    deadline.Token);
                                return details is null
                                    ? SubscriptionEnrollmentOutcome.Pending("Subscription setup is being reconciled.", null)
                                    : SubscriptionEnrollmentOutcome.Existing(details);
                            }
                        }
                        catch (SdkException reconciliationException)
                        {
                            LogProviderFailure("reconcile before collection method fallback", reference, reconciliationException);
                            return SubscriptionEnrollmentOutcome.Pending("Subscription setup is being reconciled.", null);
                        }
                        catch (OperationCanceledException)
                        {
                            return SubscriptionEnrollmentOutcome.Pending("Subscription setup is being reconciled.", null);
                        }

                        continue;
                    }

                    var reconciled = await ReconcileSubscriptionAsync(claim.Claim, customer.Value.CustomerId, plan, deadline.Token);
                    if (reconciled is not null)
                    {
                        return SubscriptionEnrollmentOutcome.Existing(reconciled);
                    }

                    await ReleaseSubscriptionClaimAsync(claim.Claim, deadline.Token);
                    throw new SubscriptionBillingRejectedException();
                }

                LogProviderFailure("create subscription", reference, exception);
                var recovered = await ReconcileSubscriptionAsync(claim.Claim, customer.Value.CustomerId, plan, CancellationToken.None);
                return recovered is null
                    ? SubscriptionEnrollmentOutcome.Pending("Subscription setup is being reconciled.", null)
                    : SubscriptionEnrollmentOutcome.Existing(recovered);
            }
            catch (OperationCanceledException)
            {
                var recovered = await ReconcileSubscriptionAsync(claim.Claim, customer.Value.CustomerId, plan, CancellationToken.None);
                return recovered is null
                    ? SubscriptionEnrollmentOutcome.Pending("Subscription setup is being reconciled.", null)
                    : SubscriptionEnrollmentOutcome.Existing(recovered);
            }
        }

        throw new SubscriptionBillingRejectedException();
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken);
        var reference = BuildReference("customer", userId);
        var claim = await _identityDb.MaxioCustomerClaims
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.UserId == userId, deadline.Token);

        int? customerId = claim?.CustomerId;
        if (customerId is null)
        {
            var customer = await ReadCustomerByReferenceAsync(reference, deadline.Token);
            if (customer is null)
            {
                return new MySubscriptionsResponse(Array.Empty<SubscriptionDto>());
            }

            customerId = customer.Id;
            if (customerId is null)
            {
                throw new SubscriptionBillingUnavailableException("Maxio returned a customer without an identifier.");
            }

            await SaveDiscoveredCustomerAsync(userId, reference, customerId.Value, deadline.Token);
        }

        IReadOnlyList<SubscriptionResponse> subscriptions;
        try
        {
            subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value },
                cancellationToken: deadline.Token);
        }
        catch (SdkException exception)
        {
            LogProviderFailure("list customer subscriptions", reference, exception);
            throw new SubscriptionBillingUnavailableException("Your subscriptions could not be loaded.");
        }

        return new MySubscriptionsResponse(subscriptions
            .Where(item => item.Subscription is not null)
            .Select(item => ToSubscription(item.Subscription!, null))
            .ToArray());
    }

    private async Task<CatalogSnapshot> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var products = new List<Product>();
        var productFamilyHandle = _settings.ProductFamilyHandle!;
        for (var page = 1; page <= MaximumProductPages; page++)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{productFamilyHandle}",
                        Page = page,
                        PerPage = ProductsPerPage
                    },
                    cancellationToken: cancellationToken);
            }
            catch (SdkException exception)
            {
                LogProviderFailure("list subscription plans", productFamilyHandle, exception);
                throw new SubscriptionBillingUnavailableException("The plan catalog could not be loaded.");
            }

            var pageProducts = response
                .Select(item => item.Product)
                .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
                .ToArray();
            products.AddRange(pageProducts);

            if (pageProducts.Length < ProductsPerPage)
            {
                return new CatalogSnapshot(products, false);
            }

            if (page == MaximumProductPages)
            {
                return new CatalogSnapshot(products, true);
            }
        }

        return new CatalogSnapshot(products, false);
    }

    private async Task<CustomerClaimResult> ClaimCustomerAsync(
        string userId,
        string customerReference,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var claim = new MaxioCustomerClaim
        {
            UserId = userId,
            CustomerReference = customerReference,
            CreatedAt = now,
            UpdatedAt = now
        };

        _identityDb.MaxioCustomerClaims.Add(claim);
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
            return new CustomerClaimResult(claim, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _identityDb.Entry(claim).State = EntityState.Detached;
            var existing = await _identityDb.MaxioCustomerClaims
                .AsNoTracking()
                .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return new CustomerClaimResult(existing, false);
        }
    }

    private async Task<CustomerAccount?> EnsureCustomerAsync(
        string userId,
        string email,
        CancellationToken cancellationToken)
    {
        var reference = BuildReference("customer", userId);
        var claimResult = await ClaimCustomerAsync(userId, reference, cancellationToken);
        if (claimResult.Claim.CustomerId is int existingId)
        {
            return new CustomerAccount(existingId, reference);
        }

        Customer? existingCustomer;
        try
        {
            existingCustomer = await ReadCustomerByReferenceAsync(reference, cancellationToken);
        }
        catch (SdkException exception)
        {
            LogProviderFailure("read customer by reference", reference, exception);
            return null;
        }

        if (existingCustomer?.Id is int foundId)
        {
            await SaveCustomerIdAsync(claimResult.Claim, foundId, cancellationToken);
            return new CustomerAccount(foundId, reference);
        }

        if (!claimResult.IsOwner)
        {
            return null;
        }

        try
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShop",
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference
                        }
                    }
                },
                new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 },
                cancellationToken: cancellationToken);

            if (response.Customer?.Id is int customerId)
            {
                await SaveCustomerIdAsync(claimResult.Claim, customerId, cancellationToken);
                return new CustomerAccount(customerId, reference);
            }

            var recovered = await ReconcileCustomerAsync(claimResult.Claim, reference, CancellationToken.None);
            return recovered is int recoveredId ? new CustomerAccount(recoveredId, reference) : null;
        }
        catch (SdkException exception)
        {
            if (IsDefiniteProviderRejection(exception))
            {
                var recovered = await ReconcileCustomerAsync(claimResult.Claim, reference, CancellationToken.None);
                if (recovered is int recoveredId)
                {
                    return new CustomerAccount(recoveredId, reference);
                }

                await ReleaseCustomerClaimAsync(claimResult.Claim, cancellationToken);
                throw new SubscriptionBillingRejectedException();
            }

            LogProviderFailure("create customer", reference, exception);
            var customerId = await ReconcileCustomerAsync(claimResult.Claim, reference, CancellationToken.None);
            return customerId is int reconciledId ? new CustomerAccount(reconciledId, reference) : null;
        }
        catch (OperationCanceledException)
        {
            var customerId = await ReconcileCustomerAsync(claimResult.Claim, reference, CancellationToken.None);
            return customerId is int reconciledId ? new CustomerAccount(reconciledId, reference) : null;
        }
    }

    private async Task<SubscriptionClaimResult> ClaimSubscriptionAsync(
        string userId,
        string planHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var claim = new MaxioSubscriptionClaim
        {
            UserId = userId,
            ProductHandle = planHandle,
            SubscriptionReference = reference,
            CreatedAt = now,
            UpdatedAt = now
        };

        _identityDb.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
            return new SubscriptionClaimResult(claim, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _identityDb.Entry(claim).State = EntityState.Detached;
            var existing = await _identityDb.MaxioSubscriptionClaims
                .AsNoTracking()
                .SingleOrDefaultAsync(item => item.UserId == userId && item.ProductHandle == planHandle, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return new SubscriptionClaimResult(existing, false);
        }
    }

    private async Task<SubscriptionDto?> ReconcileSubscriptionAsync(
        MaxioSubscriptionClaim claim,
        int customerId,
        Product plan,
        CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken, ReconciliationDeadline);
        try
        {
            var found = await FindSubscriptionByReferenceAsync(claim.SubscriptionReference, deadline.Token);
            if (found?.Id is not int subscriptionId)
            {
                return null;
            }

            await SaveSubscriptionIdAsync(claim, subscriptionId, deadline.Token);
            return await ReadSubscriptionFromCustomerAsync(
                customerId,
                claim.SubscriptionReference,
                subscriptionId,
                plan,
                deadline.Token);
        }
        catch (SdkException exception)
        {
            LogProviderFailure("reconcile subscription", claim.SubscriptionReference, exception);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<SubscriptionDto?> ReadSubscriptionFromCustomerAsync(
        int customerId,
        string reference,
        int subscriptionId,
        Product fallbackPlan,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: cancellationToken);

        var subscription = subscriptions
            .Select(item => item.Subscription)
            .FirstOrDefault(item => item is not null &&
                (item.Id == subscriptionId || string.Equals(item.Reference, reference, StringComparison.Ordinal)));

        return subscription is null ? null : ToSubscription(subscription, fallbackPlan);
    }

    private async Task<MaxioCustomerClaim> SaveDiscoveredCustomerAsync(
        string userId,
        string reference,
        int customerId,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var claim = new MaxioCustomerClaim
        {
            UserId = userId,
            CustomerReference = reference,
            CustomerId = customerId,
            CreatedAt = now,
            UpdatedAt = now
        };

        _identityDb.MaxioCustomerClaims.Add(claim);
        try
        {
            await _identityDb.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception exception) when (exception is DbUpdateException or ArgumentException)
        {
            _identityDb.Entry(claim).State = EntityState.Detached;
            var existing = await _identityDb.MaxioCustomerClaims
                .SingleAsync(item => item.UserId == userId, cancellationToken);
            if (existing.CustomerId is null)
            {
                existing.CustomerId = customerId;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
                await _identityDb.SaveChangesAsync(cancellationToken);
            }

            return existing;
        }
    }

    private async Task<Customer?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Customer;
        }
        catch (ApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int?> ReconcileCustomerAsync(
        MaxioCustomerClaim claim,
        string reference,
        CancellationToken cancellationToken)
    {
        using var deadline = CreateDeadline(cancellationToken, ReconciliationDeadline);
        try
        {
            var customer = await ReadCustomerByReferenceAsync(reference, deadline.Token);
            if (customer?.Id is not int customerId)
            {
                return null;
            }

            await SaveCustomerIdAsync(claim, customerId, deadline.Token);
            return customerId;
        }
        catch (SdkException exception)
        {
            LogProviderFailure("reconcile customer", reference, exception);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (ApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task SaveCustomerIdAsync(MaxioCustomerClaim claim, int customerId, CancellationToken cancellationToken)
    {
        var entry = _identityDb.Entry(claim);
        if (entry.State == EntityState.Detached)
        {
            _identityDb.Attach(claim);
        }

        claim.CustomerId = customerId;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task SaveSubscriptionIdAsync(MaxioSubscriptionClaim claim, int subscriptionId, CancellationToken cancellationToken)
    {
        var entry = _identityDb.Entry(claim);
        if (entry.State == EntityState.Detached)
        {
            _identityDb.Attach(claim);
        }

        claim.SubscriptionId = subscriptionId;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerClaim claim, CancellationToken cancellationToken)
    {
        _identityDb.MaxioCustomerClaims.Remove(claim);
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _identityDb.MaxioSubscriptionClaims.Remove(claim);
        await _identityDb.SaveChangesAsync(cancellationToken);
    }

    private void LogProviderFailure(string operation, string reference, Exception exception)
    {
        var statusCode = exception is ApiException apiException ? (int)apiException.StatusCode : (int?)null;
        _logger.LogWarning(
            "Maxio operation {Operation} failed for reference {Reference}; provider status {StatusCode}; {ValidationSummary}; trace {TraceId}",
            operation,
            reference,
            statusCode,
            GetSafeValidationSummary(exception),
            System.Diagnostics.Activity.Current?.TraceId.ToString());
    }

    private static string GetSafeValidationSummary(Exception exception)
    {
        if (exception is ApiException<CreateSubscriptionError> subscriptionException &&
            subscriptionException.Error.TryGetErrorListResponseModel(out var response))
        {
            var categories = response.Errors
                .Select(ClassifyValidationError)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(category => category, StringComparer.Ordinal);
            var indicators = response.Errors
                .SelectMany(GetValidationIndicators)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(indicator => indicator, StringComparer.Ordinal);
            return $"validation error count {response.Errors.Count}; field groups [{string.Join(", ", categories)}]; indicators [{string.Join(", ", indicators)}]";
        }

        return "no typed validation details";
    }

    private static string ClassifyValidationError(string error)
    {
        var categories = new[] { "customer", "product", "payment", "reference", "price", "currency", "date" };
        return categories.FirstOrDefault(category => error.Contains(category, StringComparison.OrdinalIgnoreCase)) ?? "other";
    }

    private static IEnumerable<string> GetValidationIndicators(string error)
    {
        var indicators = new[]
        {
            "automatic", "allowed", "available", "cannot", "card", "collection", "configured", "credit",
            "default", "does", "exist", "failed", "invoice", "invalid", "is", "method", "missing", "must",
            "not", "payment", "prepaid", "profile", "provided", "remittance", "required", "selected", "setup",
            "supported"
        };
        return indicators.Where(indicator => error.Contains(indicator, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsDefiniteProviderRejection(Exception exception)
    {
        if (exception is AuthSchemeException)
        {
            return true;
        }

        if (exception is not ApiException apiException)
        {
            return false;
        }

        var status = (int)apiException.StatusCode;
        return status is >= 400 and < 500 &&
            apiException.StatusCode != HttpStatusCode.RequestTimeout &&
            apiException.StatusCode != HttpStatusCode.TooManyRequests;
    }

    private static bool IsPaymentCollectionMethodRejection(Exception exception) =>
        exception is ApiException<CreateSubscriptionError> subscriptionException &&
        subscriptionException.Error.TryGetErrorListResponseModel(out var response) &&
        response.Errors.Count > 0 &&
        response.Errors.All(error =>
            error.Contains("payment method", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("payment_method", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("payment collection method", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("payment_collection_method", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("collection", StringComparison.OrdinalIgnoreCase) &&
            error.Contains("method", StringComparison.OrdinalIgnoreCase));

    private static SubscriptionPlanDto ToPlan(Product product) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.ToString());

    private static SubscriptionDto ToSubscription(Subscription subscription, Product? fallbackPlan) => new(
        subscription.Id,
        subscription.Reference,
        subscription.Product?.Handle ?? fallbackPlan?.Handle,
        subscription.Product?.Name ?? fallbackPlan?.Name,
        subscription.ProductPriceInCents ?? fallbackPlan?.PriceInCents,
        subscription.Currency,
        subscription.State?.ToString(),
        subscription.NextAssessmentAt);

    private static string BuildReference(string kind, string userId, string? planHandle = null)
    {
        var input = planHandle is null ? $"{kind}:{userId}" : $"{kind}:{userId}:{planHandle}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
        return $"eshop-{kind}-{hash[..32]}";
    }

    private static CancellationTokenSource CreateDeadline(
        CancellationToken cancellationToken,
        TimeSpan? duration = null)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(duration ?? RequestDeadline);
        return deadline;
    }

    private sealed record CatalogSnapshot(IReadOnlyList<Product> Products, bool IsTruncated);

    private sealed record CustomerClaimResult(MaxioCustomerClaim Claim, bool IsOwner);

    private sealed record SubscriptionClaimResult(MaxioSubscriptionClaim Claim, bool IsOwner);

    private readonly record struct CustomerAccount(int CustomerId, string CustomerReference);
}

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsTruncated);

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

public sealed record SubscriptionEnrollmentOutcome(
    string Status,
    string Message,
    SubscriptionDto? Subscription)
{
    public static SubscriptionEnrollmentOutcome Created(SubscriptionDto subscription) =>
        new("created", "Subscription created.", subscription);

    public static SubscriptionEnrollmentOutcome Existing(SubscriptionDto subscription) =>
        new("existing", "Subscription is already set up for this plan.", subscription);

    public static SubscriptionEnrollmentOutcome Pending(string message, SubscriptionDto? subscription) =>
        new("pending", message, subscription);
}

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

public sealed record SubscriptionDto(
    int? SubscriptionId,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingDate);

public sealed class SubscriptionBillingRequestException(string message) : Exception(message);

public sealed class SubscriptionIdentityException() : Exception("The authenticated eShop account is no longer available.");

public sealed class SubscriptionPlanNotFoundException() : Exception("The requested plan is not currently offered.");

public sealed class SubscriptionBillingRejectedException() : Exception("Maxio rejected the subscription request.");

public sealed class SubscriptionBillingUnavailableException(string message) : Exception(message);
