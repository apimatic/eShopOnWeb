using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Configuration;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Services;

public interface ISubscriptionBillingService
{
    Task<SubscriptionCatalogResult> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionView> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionView>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken);
}

/// <summary>
/// Maxio is the system of record; this service owns the app-side claims, reference derivation,
/// page-bounded reads and reconciliation of writes whose outcome Maxio did not make clear.
/// </summary>
public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private const int ProductsPerPage = 200;
    private const int MaxProductPages = 10;
    private const int MaxCustomerPages = 5;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;
    private readonly TimeSpan _callBudget;

    public SubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        MaxioSettings settings,
        ILogger<SubscriptionBillingService> logger,
        TimeSpan? callBudget = null)
    {
        _client = client;
        _db = db;
        _settings = settings;
        _logger = logger;
        _callBudget = callBudget ?? TimeSpan.FromSeconds(25);
    }

    public async Task<SubscriptionCatalogResult> GetPlansAsync(CancellationToken cancellationToken)
    {
        var familyId = await GetFamilyIdAsync(cancellationToken);
        var plans = new List<SubscriptionPlanView>();

        for (var page = 1; page <= MaxProductPages; page++)
        {
            var batch = await Guarded(
                ct => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Page = page,
                        PerPage = ProductsPerPage
                    },
                    cancellationToken: ct),
                "ListProductsForProductFamily",
                ex => ex is ApiException<ListProductsForProductFamilyError> typed
                    ? MaxioErrorTranslator.FromApiStatus(
                        typed.StatusCode,
                        "ListProductsForProductFamily",
                        typed.Error.TryGetString(out var message) ? message : null,
                        typed)
                    : null,
                cancellationToken);

            plans.AddRange(batch.Select(ToPlanView).Where(p => p is not null).Select(p => p!));

            if (batch.Count < ProductsPerPage)
            {
                return new SubscriptionCatalogResult(plans, false);
            }
        }

        // The caller must know the catalog may be incomplete; a log line is not a signal.
        _logger.LogWarning("Product catalog page cap of {MaxPages} reached.", MaxProductPages);
        return new SubscriptionCatalogResult(plans, true);
    }

    public async Task<SubscriptionView> SubscribeAsync(
        string userName, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new MaxioBillingException(401, "A valid bearer token is required.", outcomeUnknown: false);
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioBillingException(400, "A planHandle is required.", outcomeUnknown: false);
        }

        var customerId = await EnsureCustomerAsync(userName, cancellationToken);

        var catalog = await GetPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(
            p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw MaxioErrorTranslator.FromNotFound($"Plan '{planHandle}' is not available in this catalog.");
        }

        var reference = SubscriptionReferenceFactory.SubscriptionReference(userName, plan.Handle);
        var acquisition = await TryAcquireClaimAsync(
            ClaimKey(SubscriptionClaimKind.Subscription, reference),
            SubscriptionClaimKind.Subscription,
            reference,
            cancellationToken);

        if (acquisition.Claim is null)
        {
            // A completed claim means the earlier request succeeded: return that subscription
            // rather than creating a second one. A pending claim is still in flight -> conflict.
            var previous = acquisition.Existing;
            if (previous?.Status == SubscriptionClaimStatus.Completed)
            {
                var alreadyCreated = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (alreadyCreated is not null)
                {
                    return ToSubscriptionView(alreadyCreated, plan);
                }
            }

            throw MaxioErrorTranslator.FromConflict(
                "A subscription request for this plan is already in progress.");
        }

        var claim = acquisition.Claim;
        try
        {
            // A lost claim from an earlier process must not produce a second subscription.
            var existing = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                await CompleteClaimAsync(claim, SubscriptionId(existing), cancellationToken);
                return ToSubscriptionView(existing, plan);
            }

            SubscriptionResponse created;
            try
            {
                created = await Guarded(
                    ct => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductId = plan.ProductId,
                                    CustomerId = customerId,
                                    Reference = reference,
                                    // A future first billing date avoids an immediate charge; the
                                    // seeded plans need no card, so no payment profile is supplied.
                                    NextBillingAt = DateTimeOffset.UtcNow.AddMonths(1)
                                }
                            }
                        },
                        // POSTs are not retried: an at-most-one send is combined with the claim above.
                        new RequestOptions { MaxRetries = 0 },
                        ct),
                    "CreateSubscription",
                    ex => ex is ApiException<CreateSubscriptionError> typed
                        ? MaxioErrorTranslator.FromApiStatus(
                            typed.StatusCode,
                            "CreateSubscription",
                            typed.Error.TryGetErrorListResponseModel(out var model)
                                ? string.Join("; ", model.Errors.Take(3))
                                : null,
                            typed)
                        : null,
                    cancellationToken);
            }
            catch (MaxioBillingException ex) when (ex.OutcomeUnknown)
            {
                var adopted = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (adopted is null)
                {
                    _logger.LogWarning("Subscription outcome for reference {Reference} remains unknown.", reference);
                    throw;
                }

                _logger.LogWarning("Adopted subscription {Reference} after an ambiguous write.", reference);
                await CompleteClaimAsync(claim, SubscriptionId(adopted), cancellationToken);
                return ToSubscriptionView(adopted, plan);
            }

            var subscription = created.Subscription
                ?? throw new MaxioBillingException(502, "Maxio CreateSubscription returned no subscription.");
            await CompleteClaimAsync(claim, SubscriptionId(subscription), cancellationToken);
            _logger.LogInformation(
                "Subscription {SubscriptionId} created for reference {Reference}.",
                subscription.Id,
                reference);
            return ToSubscriptionView(subscription, plan);
        }
        catch
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionView>> GetMySubscriptionsAsync(
        string userName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new MaxioBillingException(401, "A valid bearer token is required.", outcomeUnknown: false);
        }

        var reference = SubscriptionReferenceFactory.CustomerReference(userName);
        var lookup = await FindCustomerAsync(reference, cancellationToken);
        if (lookup.Id is not int customerId)
        {
            if (lookup.Truncated)
            {
                throw new MaxioBillingException(502, "The Maxio customer search was inconclusive.");
            }

            return Array.Empty<SubscriptionView>();
        }

        var subscriptions = await Guarded(
            ct => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct),
            "ListCustomerSubscriptions",
            typed: null,
            cancellationToken);

        return subscriptions
            .Where(response => response.Subscription is not null)
            .Select(response => ToSubscriptionView(response.Subscription!, null))
            .ToList();
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        var reference = SubscriptionReferenceFactory.CustomerReference(userName);
        var acquisition = await TryAcquireClaimAsync(
            ClaimKey(SubscriptionClaimKind.Customer, reference),
            SubscriptionClaimKind.Customer,
            reference,
            cancellationToken);

        if (acquisition.Claim is null)
        {
            if (acquisition.Existing?.Status == SubscriptionClaimStatus.Completed
                && int.TryParse(acquisition.Existing.ProviderId, out var existingCustomerId))
            {
                return existingCustomerId;
            }

            throw MaxioErrorTranslator.FromConflict(
                "A Maxio customer enrollment for this account is already in progress.");
        }

        var claim = acquisition.Claim;
        try
        {
            var existing = await FindCustomerAsync(reference, cancellationToken);
            if (existing.Id is int foundId)
            {
                await CompleteClaimAsync(claim, foundId.ToString(CultureInfo.InvariantCulture), cancellationToken);
                return foundId;
            }

            if (existing.Truncated)
            {
                throw new MaxioBillingException(502, "The Maxio customer search was inconclusive; refusing to create a duplicate.");
            }

            var (firstName, lastName) = SubscriptionReferenceFactory.DeriveCustomerName(userName);
            CustomerResponse created;
            try
            {
                created = await Guarded(
                    ct => _client.Customers.CreateCustomer(
                        new CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = firstName,
                                    LastName = lastName,
                                    Email = userName.Trim(),
                                    Reference = reference
                                }
                            }
                        },
                        new RequestOptions { MaxRetries = 0 },
                        ct),
                    "CreateCustomer",
                    ex => ex is ApiException<CreateCustomerError> typed
                        ? MaxioErrorTranslator.FromApiStatus(
                            typed.StatusCode,
                            "CreateCustomer",
                            DescribeCustomerError(typed.Error),
                            typed)
                        : null,
                    cancellationToken);
            }
            catch (MaxioBillingException ex) when (ex.OutcomeUnknown)
            {
                var adopted = await FindCustomerAsync(reference, cancellationToken);
                if (adopted.Id is not int adoptedId)
                {
                    _logger.LogWarning("Customer outcome for reference {Reference} remains unknown.", reference);
                    throw;
                }

                _logger.LogWarning("Adopted customer {Reference} after an ambiguous write.", reference);
                await CompleteClaimAsync(claim, adoptedId.ToString(CultureInfo.InvariantCulture), cancellationToken);
                return adoptedId;
            }

            var customerId = created.Customer.Id
                ?? throw new MaxioBillingException(502, "Maxio CreateCustomer returned no customer id.");
            await CompleteClaimAsync(claim, customerId.ToString(CultureInfo.InvariantCulture), cancellationToken);
            _logger.LogInformation("Customer {CustomerId} resolved for reference {Reference}.", customerId, reference);
            return customerId;
        }
        catch
        {
            await ReleaseClaimAsync(claim, cancellationToken);
            throw;
        }
    }

    private async Task<int> GetFamilyIdAsync(CancellationToken cancellationToken)
    {
        var families = await Guarded(
            ct => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(),
                cancellationToken: ct),
            "ListProductFamilies",
            typed: null,
            cancellationToken);

        var family = families
            .Select(response => response.ProductFamily)
            .FirstOrDefault(f => f is not null
                && string.Equals(f.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal));
        if (family?.Id is not int id)
        {
            throw new MaxioBillingException(
                502, "The configured Maxio product family was not found on this site.", outcomeUnknown: false);
        }

        return id;
    }

    private async Task<CustomerLookup> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        for (var page = 1; page <= MaxCustomerPages; page++)
        {
            var batch = await Guarded(
                ct => _client.Customers.ListCustomers(
                    new ListCustomersRequest { Q = reference, Page = page, PerPage = ProductsPerPage },
                    cancellationToken: ct),
                "ListCustomers",
                typed: null,
                cancellationToken);

            var match = batch
                .Select(response => response.Customer)
                .FirstOrDefault(customer => customer is not null
                    && string.Equals(customer.Reference, reference, StringComparison.Ordinal));
            if (match?.Id is int id)
            {
                return new CustomerLookup(id, false);
            }

            if (batch.Count < ProductsPerPage)
            {
                return new CustomerLookup(null, false);
            }
        }

        _logger.LogWarning("Customer search page cap of {MaxPages} reached.", MaxCustomerPages);
        return new CustomerLookup(null, true);
    }

    private async Task<SubscriptionResponse?> FindSubscriptionByReferenceAsync(
        string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await Guarded(
                ct => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: ct),
                "FindSubscription",
                ex => ex is ApiException<FindSubscriptionError> typed
                    ? typed.Error.TryGetNoContent(out _)
                        ? MaxioErrorTranslator.FromNotFound("No subscription exists for this reference.")
                        : MaxioErrorTranslator.FromApiStatus(
                            typed.StatusCode, "FindSubscription", "The provider rejected the lookup.", typed)
                    : null,
                cancellationToken);
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<T> Guarded<T>(
        Func<CancellationToken, Task<T>> call,
        string operation,
        Func<Exception, MaxioBillingException?>? typed,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_callBudget);

        try
        {
            return await call(cts.Token);
        }
        catch (Exception ex) when (typed?.Invoke(ex) is { } mapped)
        {
            throw mapped;
        }
        catch (ApiException<RawError> ex)
        {
            throw MaxioErrorTranslator.FromApiStatus(ex.StatusCode, operation, ex.Error.ReadAsString(), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw MaxioErrorTranslator.FromDeserialization(ex, operation);
        }
        catch (SdkTimeoutException ex)
        {
            throw MaxioErrorTranslator.FromTimeout(ex, operation);
        }
        catch (SdkConnectionException ex)
        {
            throw MaxioErrorTranslator.FromConnection(ex, operation);
        }
        catch (AuthSchemeException ex)
        {
            throw MaxioErrorTranslator.FromAuthentication(ex, operation);
        }
    }

    private async Task<ClaimAcquisition> TryAcquireClaimAsync(
        string key, string kind, string reference, CancellationToken cancellationToken)
    {
        var claim = new SubscriptionClaim(key, kind, reference, DateTimeOffset.UtcNow);
        try
        {
            _db.SubscriptionClaims.Add(claim);
            await _db.SaveChangesAsync(cancellationToken);
            return new ClaimAcquisition(claim, null);
        }
        catch (Exception ex) when (IsDuplicateKeyFailure(ex))
        {
            // The primary key refuses the second claim before any SDK call. EF Core's in-memory
            // provider raises ArgumentException/InvalidOperationException; SQL Server raises
            // DbUpdateException. Detach the losing instance so this scope can serve the read.
            var tracked = _db.ChangeTracker.Entries<SubscriptionClaim>()
                .FirstOrDefault(entry => entry.Entity.Key == key);
            if (tracked is not null)
            {
                tracked.State = EntityState.Detached;
            }
            else
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            _logger.LogWarning("Duplicate {Kind} claim {Reference} refused.", kind, reference);
            var earlier = await _db.SubscriptionClaims.AsNoTracking()
                .FirstOrDefaultAsync(existing => existing.Key == key, CancellationToken.None);
            return new ClaimAcquisition(null, earlier);
        }
    }

    private async Task CompleteClaimAsync(
        SubscriptionClaim claim, string providerId, CancellationToken cancellationToken)
    {
        claim.Complete(providerId, DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReleaseClaimAsync(SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        if (!claim.IsPending)
        {
            return;
        }

        claim.Release(DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static string ClaimKey(string kind, string reference) => kind + ":" + reference;

    private static bool IsDuplicateKeyFailure(Exception ex) => ex switch
    {
        DbUpdateException => true,
        ArgumentException argument => argument.Message.Contains("same key", StringComparison.OrdinalIgnoreCase),
        InvalidOperationException invalid => invalid.Message.Contains("cannot be tracked", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static string DescribeCustomerError(CreateCustomerError error)
    {
        if (!error.TryGetCustomerErrorResponseModel(out var model) || model.Errors is null)
        {
            return "The provider rejected the customer request.";
        }

        return model.Errors.Match(
            onCustomerError: customerError => customerError.Customer ?? "customer validation failed",
            onListOfString: messages => string.Join("; ", messages.Take(3)),
            otherwise: _ => "customer validation failed");
    }

    private static SubscriptionPlanView? ToPlanView(ProductResponse response)
    {
        var product = response.Product;
        if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.Id is not int)
        {
            return null;
        }

        var price = product.PriceInCents ?? 0;
        return new SubscriptionPlanView(
            product.Id.Value,
            product.Handle,
            product.Name ?? product.Handle,
            price,
            price / 100m,
            product.Interval,
            product.IntervalUnit?.Value);
    }

    private static SubscriptionView ToSubscriptionView(
        SubscriptionResponse response, SubscriptionPlanView? plan)
    {
        var subscription = response.Subscription
            ?? throw new MaxioBillingException(502, "Maxio returned an empty subscription.");
        return ToSubscriptionView(subscription, plan);
    }

    private static SubscriptionView ToSubscriptionView(Subscription subscription, SubscriptionPlanView? plan)
    {
        return new SubscriptionView(
            subscription.Id ?? 0,
            subscription.Reference ?? string.Empty,
            subscription.Product?.Handle ?? plan?.Handle ?? string.Empty,
            subscription.Product?.Name ?? plan?.Name ?? string.Empty,
            subscription.ProductPriceInCents ?? plan?.PriceInCents,
            subscription.State?.Value,
            subscription.CurrentPeriodEndsAt);
    }

    private static string SubscriptionId(SubscriptionResponse response) =>
        (response.Subscription?.Id ?? 0).ToString(CultureInfo.InvariantCulture);

    private static string SubscriptionId(Subscription subscription) =>
        (subscription.Id ?? 0).ToString(CultureInfo.InvariantCulture);

    private readonly record struct CustomerLookup(int? Id, bool Truncated);

    private readonly record struct ClaimAcquisition(SubscriptionClaim? Claim, SubscriptionClaim? Existing);
}
