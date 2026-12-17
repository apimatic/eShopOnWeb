using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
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
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioCreateCustomer = MaxioAdvancedBilling.Models.CreateCustomer;
using MaxioCreateCustomerRequest = MaxioAdvancedBilling.Models.CreateCustomerRequest;
using MaxioCreateSubscription = MaxioAdvancedBilling.Models.CreateSubscription;
using MaxioCreateSubscriptionRequest = MaxioAdvancedBilling.Models.CreateSubscriptionRequest;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioSubscriptionState = MaxioAdvancedBilling.Models.Enums.SubscriptionState;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PerPage = 200;
    private const int MaxPages = 10;
    private const int MaxErrorLength = 500;
    private static readonly TimeSpan TotalTimeoutBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        CatalogContext db,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger,
        IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _db = db;
        _settings = settings.Value;
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
    }

    private string CorrelationId => _httpContextAccessor.HttpContext?.TraceIdentifier ?? "none";

    public async Task<SubscriptionPlansResult> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        try
        {
            var (products, truncated) = await FetchFamilyProductsAsync(budget.Token);
            var plans = products
                .Select(MapPlan)
                .OrderBy(p => p.PriceInCents ?? long.MaxValue)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new SubscriptionPlansResult(plans, truncated);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio ListProductsForProductFamily timed out for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(504, "The billing provider did not respond within the request time limit.");
        }
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userId, string productHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new SubscriptionBillingException(401, "Authenticated user identity is required.");
        }

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new SubscriptionBillingException(400, "ProductHandle is required.");
        }

        using var budget = CreateBudget(cancellationToken);
        var token = budget.Token;
        try
        {
            var (products, truncated) = await FetchFamilyProductsAsync(token);
            var product = products.FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.Ordinal));
            if (product is null)
            {
                if (truncated)
                {
                    throw new SubscriptionBillingException(503, "The subscription plan catalog is too large to validate the requested plan.");
                }

                throw new SubscriptionBillingException(400, $"Unknown subscription plan '{productHandle}'.");
            }

            var customerId = await EnsureCustomerAsync(userId, token);
            var paymentCollectionMethod = product.RequireCreditCard == false
                ? CollectionMethod.Remittance
                : CollectionMethod.Automatic;
            var subscription = await EnsureSubscriptionAsync(userId, productHandle, customerId, paymentCollectionMethod, token);
            return MapSubscription(subscription, product);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio subscription flow timed out for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(504, "The billing provider did not respond within the request time limit.");
        }
    }

    public async Task<MySubscriptionsResult> GetMySubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new SubscriptionBillingException(401, "Authenticated user identity is required.");
        }

        using var budget = CreateBudget(cancellationToken);
        try
        {
            var token = budget.Token;
            int? customerId = null;

            var link = await _db.MaxioCustomerLinks.AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == userId, token);
            if (link is not null && link.State == MaxioClaimState.Settled && link.MaxioCustomerId.HasValue)
            {
                customerId = link.MaxioCustomerId;
            }
            else
            {
                var reference = link?.Reference ?? userId;
                customerId = await ReadCustomerByReferenceAsync(reference, token);
                if (customerId.HasValue && link is null)
                {
                    await UpsertSettledCustomerLinkAsync(userId, reference, customerId.Value, token);
                }
            }

            if (!customerId.HasValue)
            {
                return new MySubscriptionsResult(Array.Empty<SubscriptionDto>(), false);
            }

            var (subscriptions, truncated) = await FetchSubscriptionsAsync(customerId.Value, token);
            return new MySubscriptionsResult(subscriptions.Select(s => MapSubscription(s)).ToList(), truncated);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio ListSubscriptions timed out for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(504, "The billing provider did not respond within the request time limit.");
        }
    }

    private CancellationTokenSource CreateBudget(CancellationToken callerToken)
    {
        var aborted = _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, aborted);
        cts.CancelAfter(TotalTimeoutBudget);
        return cts;
    }

    private async Task<(List<Product> Products, bool Truncated)> FetchFamilyProductsAsync(CancellationToken token)
    {
        var products = new List<Product>();
        var truncated = false;

        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = PerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: token);

                var pageItems = response ?? Array.Empty<ProductResponse>();
                foreach (var item in pageItems)
                {
                    var product = item.Product;
                    if (product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
                    {
                        products.Add(product);
                    }
                }

                if (pageItems.Count < PerPage)
                {
                    break;
                }

                if (page == MaxPages)
                {
                    truncated = true;
                }
            }
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            var detail = ex.Error.Match(onString: s => s, otherwise: raw => SafeRaw(raw));
            _logger.LogWarning("Maxio ListProductsForProductFamily rejected with HTTP {StatusCode} for correlation {CorrelationId}: {Detail}",
                (int)ex.StatusCode, CorrelationId, detail);
            throw MapProviderStatus("ListProductsForProductFamily", ex.StatusCode, detail, false);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio ListProductsForProductFamily returned an unreadable body for correlation {CorrelationId}.", CorrelationId);
            throw MapDeserialization("ListProductsForProductFamily", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio ListProductsForProductFamily timed out for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(504, "The billing provider did not respond within the request time limit.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio ListProductsForProductFamily connection failed for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(503, "Billing provider is unavailable.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio ListProductsForProductFamily credentials unavailable for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(502, "Billing provider is unavailable.");
        }

        return (products, truncated);
    }

    private async Task<(List<MaxioSubscription> Subscriptions, bool Truncated)> FetchSubscriptionsAsync(int customerId, CancellationToken token)
    {
        var subscriptions = new List<MaxioSubscription>();
        var truncated = false;

        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var response = await _client.Subscriptions.ListSubscriptions(
                    new ListSubscriptionsRequest
                    {
                        CustomerId = customerId,
                        Page = page,
                        PerPage = PerPage
                    },
                    cancellationToken: token);

                var pageItems = response ?? Array.Empty<SubscriptionResponse>();
                foreach (var item in pageItems)
                {
                    if (item.Subscription is not null)
                    {
                        subscriptions.Add(item.Subscription);
                    }
                }

                if (pageItems.Count < PerPage)
                {
                    break;
                }

                if (page == MaxPages)
                {
                    truncated = true;
                }
            }
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio ListSubscriptions rejected with HTTP {StatusCode} for correlation {CorrelationId}.",
                (int)ex.StatusCode, CorrelationId);
            throw MapProviderStatus("ListSubscriptions", ex.StatusCode, SafeRaw(ex.Error), false);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio ListSubscriptions returned an unreadable body for correlation {CorrelationId}.", CorrelationId);
            throw MapDeserialization("ListSubscriptions", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio ListSubscriptions timed out for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(504, "The billing provider did not respond within the request time limit.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio ListSubscriptions connection failed for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(503, "Billing provider is unavailable.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio ListSubscriptions credentials unavailable for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(502, "Billing provider is unavailable.");
        }

        return (subscriptions, truncated);
    }

    private async Task<int> EnsureCustomerAsync(string userId, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var link = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(x => x.UserId == userId, token);

        if (link is not null)
        {
            if (link.State == MaxioClaimState.Settled && link.MaxioCustomerId.HasValue)
            {
                return link.MaxioCustomerId.Value;
            }

            if (link.State == MaxioClaimState.Pending)
            {
                throw new SubscriptionBillingException(409, "A subscription request for this account is already in progress. Please retry shortly.");
            }

            var reconciled = await ReadCustomerByReferenceAsync(link.Reference, token);
            if (reconciled.HasValue)
            {
                link.MaxioCustomerId = reconciled;
                link.State = MaxioClaimState.Settled;
                link.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(token);
                return reconciled.Value;
            }

            _db.MaxioCustomerLinks.Remove(link);
            await _db.SaveChangesAsync(token);
        }

        var providerCustomerId = await ReadCustomerByReferenceAsync(userId, token);
        if (providerCustomerId.HasValue)
        {
            await UpsertSettledCustomerLinkAsync(userId, userId, providerCustomerId.Value, token);
            return providerCustomerId.Value;
        }

        var claim = new MaxioCustomerLink
        {
            UserId = userId,
            Reference = userId,
            State = MaxioClaimState.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.MaxioCustomerLinks.Add(claim);

        try
        {
            await _db.SaveChangesAsync(token);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var raced = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, token);
            if (raced is null)
            {
                throw;
            }

            return await ResolveExistingCustomerLinkAsync(raced, token);
        }

        return await CreateProviderCustomerAsync(claim, userId, token);
    }

    private async Task<int> ResolveExistingCustomerLinkAsync(MaxioCustomerLink existing, CancellationToken token)
    {
        if (existing.State == MaxioClaimState.Settled && existing.MaxioCustomerId.HasValue)
        {
            return existing.MaxioCustomerId.Value;
        }

        if (existing.State == MaxioClaimState.Pending)
        {
            throw new SubscriptionBillingException(409, "A subscription request for this account is already in progress. Please retry shortly.");
        }

        var reconciled = await ReadCustomerByReferenceAsync(existing.Reference, token);
        if (reconciled.HasValue)
        {
            var tracked = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(x => x.UserId == existing.UserId, token);
            if (tracked is not null)
            {
                tracked.MaxioCustomerId = reconciled;
                tracked.State = MaxioClaimState.Settled;
                tracked.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(token);
            }

            return reconciled.Value;
        }

        throw new SubscriptionBillingException(503, "The outcome of a previous customer request is unknown. Please retry shortly.");
    }

    private async Task UpsertSettledCustomerLinkAsync(string userId, string reference, int customerId, CancellationToken token)
    {
        var existing = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(x => x.UserId == userId, token);
        if (existing is not null)
        {
            existing.Reference = reference;
            existing.MaxioCustomerId = customerId;
            existing.State = MaxioClaimState.Settled;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(token);
            return;
        }

        var link = new MaxioCustomerLink
        {
            UserId = userId,
            Reference = reference,
            MaxioCustomerId = customerId,
            State = MaxioClaimState.Settled,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.MaxioCustomerLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync(token);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(link).State = EntityState.Detached;
        }
    }

    private async Task<int> CreateProviderCustomerAsync(MaxioCustomerLink claim, string userId, CancellationToken token)
    {
        var (firstName, lastName, email) = BuildCustomerProfile(userId);

        try
        {
            var request = new CreateCustomerOperationRequest
            {
                Body = new MaxioCreateCustomerRequest
                {
                    Customer = new MaxioCreateCustomer
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = email,
                        Reference = claim.Reference
                    }
                }
            };

            var response = await _client.Customers.CreateCustomer(
                request,
                new RequestOptions { MaxRetries = 0 },
                cancellationToken: token);

            var customerId = response?.Customer?.Id;
            if (!customerId.HasValue)
            {
                return await SettleCustomerUnknownAsync(claim, null);
            }

            claim.MaxioCustomerId = customerId.Value;
            claim.State = MaxioClaimState.Settled;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(token);
            return customerId.Value;
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = ex.Error.Match(
                onCustomerErrorResponseModel: model => ExtractCustomerError(model),
                otherwise: raw => SafeRaw(raw));
            _logger.LogWarning("Maxio CreateCustomer rejected with HTTP {StatusCode} for correlation {CorrelationId}: {Detail}",
                (int)ex.StatusCode, CorrelationId, detail);

            var reconciled = await TryFindCustomerQuietlyAsync(claim.Reference);
            if (reconciled.HasValue)
            {
                claim.MaxioCustomerId = reconciled;
                claim.State = MaxioClaimState.Settled;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await TrySaveClaimAsync(claim);
                return reconciled.Value;
            }

            await ReleaseCustomerClaimAsync(claim);
            throw MapProviderStatus("CreateCustomer", ex.StatusCode, detail, true);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccess(ex.StatusCode))
            {
                return await SettleCustomerUnknownAsync(claim, ex);
            }

            _logger.LogError(ex, "Maxio CreateCustomer returned an unreadable error body for correlation {CorrelationId}.", CorrelationId);
            await ReleaseCustomerClaimAsync(claim);
            throw MapDeserialization("CreateCustomer", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio CreateCustomer timed out for correlation {CorrelationId}.", CorrelationId);
            return await SettleCustomerUnknownAsync(claim, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio CreateCustomer connection failed for correlation {CorrelationId}.", CorrelationId);
            return await SettleCustomerUnknownAsync(claim, ex);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateCustomer was canceled; reconciling outcome for correlation {CorrelationId}.", CorrelationId);
            return await SettleCustomerUnknownAsync(claim, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio CreateCustomer credentials unavailable for correlation {CorrelationId}.", CorrelationId);
            await ReleaseCustomerClaimAsync(claim);
            throw new SubscriptionBillingException(502, "Billing provider is unavailable.");
        }
    }

    private async Task<int> SettleCustomerUnknownAsync(MaxioCustomerLink claim, Exception? exception)
    {
        int? found;
        try
        {
            using var cts = new CancellationTokenSource(ReconcileBudget);
            found = await ReadCustomerByReferenceAsync(claim.Reference, cts.Token);
        }
        catch (Exception ex)
        {
            claim.State = MaxioClaimState.Unknown;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await TrySaveClaimAsync(claim);
            _logger.LogError(ex, "Maxio CreateCustomer outcome could not be settled for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(503, "The billing provider outcome is unknown. Please retry; the request will be reconciled.");
        }

        if (found.HasValue)
        {
            claim.MaxioCustomerId = found;
            claim.State = MaxioClaimState.Settled;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await TrySaveClaimAsync(claim);
            _logger.LogInformation("Maxio CreateCustomer reconciled for correlation {CorrelationId}.", CorrelationId);
            return found.Value;
        }

        await ReleaseCustomerClaimAsync(claim);
        _logger.LogError(exception, "Maxio CreateCustomer did not land after reconciliation for correlation {CorrelationId}.", CorrelationId);
        throw new SubscriptionBillingException(502, "The billing provider connection failed and no customer was created. Please retry.");
    }

    private async Task<int?> TryFindCustomerQuietlyAsync(string reference)
    {
        try
        {
            using var cts = new CancellationTokenSource(ReconcileBudget);
            return await ReadCustomerByReferenceAsync(reference, cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Maxio customer reconciliation read failed for correlation {CorrelationId}.", CorrelationId);
            return null;
        }
    }

    private async Task ReleaseCustomerClaimAsync(MaxioCustomerLink claim)
    {
        try
        {
            _db.MaxioCustomerLinks.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to release Maxio customer claim for correlation {CorrelationId}.", CorrelationId);
        }
    }

    private async Task<MaxioSubscription> EnsureSubscriptionAsync(
        string userId,
        string productHandle,
        int customerId,
        CollectionMethod paymentCollectionMethod,
        CancellationToken token)
    {
        var existing = await _db.MaxioSubscriptionClaims
            .FirstOrDefaultAsync(x => x.UserId == userId && x.ProductHandle == productHandle, token);

        if (existing is not null)
        {
            if (existing.State == MaxioClaimState.Pending)
            {
                throw new SubscriptionBillingException(409, "A subscription request for this plan is already in progress. Please retry shortly.");
            }

            var current = await FindSubscriptionAsync(existing.Reference, token);
            if (current is not null)
            {
                if (existing.State != MaxioClaimState.Settled || !existing.MaxioSubscriptionId.HasValue)
                {
                    existing.MaxioCustomerId = customerId;
                    existing.MaxioSubscriptionId = current.Id;
                    existing.State = MaxioClaimState.Settled;
                    existing.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(token);
                }

                return current;
            }

            _db.MaxioSubscriptionClaims.Remove(existing);
            await _db.SaveChangesAsync(token);
        }

        var now = DateTimeOffset.UtcNow;
        var reference = BuildSubscriptionReference(userId, productHandle);
        var claim = new MaxioSubscriptionClaim
        {
            UserId = userId,
            ProductHandle = productHandle,
            Reference = reference,
            MaxioCustomerId = customerId,
            State = MaxioClaimState.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.MaxioSubscriptionClaims.Add(claim);

        try
        {
            await _db.SaveChangesAsync(token);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var raced = await _db.MaxioSubscriptionClaims.AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == userId && x.ProductHandle == productHandle, token);
            if (raced is null)
            {
                throw;
            }

            return await ResolveExistingSubscriptionClaimAsync(raced, token);
        }

        return await CreateProviderSubscriptionAsync(claim, productHandle, customerId, paymentCollectionMethod, token);
    }

    private async Task<MaxioSubscription> ResolveExistingSubscriptionClaimAsync(MaxioSubscriptionClaim existing, CancellationToken token)
    {
        if (existing.State == MaxioClaimState.Pending)
        {
            throw new SubscriptionBillingException(409, "A subscription request for this plan is already in progress. Please retry shortly.");
        }

        var current = await FindSubscriptionAsync(existing.Reference, token);
        if (current is not null)
        {
            var tracked = await _db.MaxioSubscriptionClaims
                .FirstOrDefaultAsync(x => x.UserId == existing.UserId && x.ProductHandle == existing.ProductHandle, token);
            if (tracked is not null && tracked.State != MaxioClaimState.Settled)
            {
                tracked.MaxioSubscriptionId = current.Id;
                tracked.State = MaxioClaimState.Settled;
                tracked.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(token);
            }

            return current;
        }

        throw new SubscriptionBillingException(503, "The outcome of a previous subscription request is unknown. Please retry shortly.");
    }

    private async Task<MaxioSubscription> CreateProviderSubscriptionAsync(
        MaxioSubscriptionClaim claim,
        string productHandle,
        int customerId,
        CollectionMethod paymentCollectionMethod,
        CancellationToken token)
    {
        try
        {
            var request = new CreateSubscriptionOperationRequest
            {
                Body = new MaxioCreateSubscriptionRequest
                {
                    Subscription = new MaxioCreateSubscription
                    {
                        ProductHandle = productHandle,
                        CustomerId = customerId,
                        Reference = claim.Reference,
                        PaymentCollectionMethod = paymentCollectionMethod
                    }
                }
            };

            var response = await _client.Subscriptions.CreateSubscription(
                request,
                new RequestOptions { MaxRetries = 0 },
                cancellationToken: token);

            var subscription = response?.Subscription;
            if (subscription?.Id is null)
            {
                return await SettleSubscriptionUnknownAsync(claim, null);
            }

            claim.MaxioCustomerId = customerId;
            claim.MaxioSubscriptionId = subscription.Id;
            claim.State = MaxioClaimState.Settled;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(token);
            return subscription;
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var detail = ex.Error.Match(
                onErrorListResponseModel: model => string.Join("; ", model.Errors),
                otherwise: raw => SafeRaw(raw));
            _logger.LogWarning("Maxio CreateSubscription rejected with HTTP {StatusCode} for correlation {CorrelationId}: {Detail}",
                (int)ex.StatusCode, CorrelationId, detail);

            var reconciled = await TryFindSubscriptionQuietlyAsync(claim.Reference);
            if (reconciled is not null)
            {
                claim.MaxioSubscriptionId = reconciled.Id;
                claim.State = MaxioClaimState.Settled;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await TrySaveClaimAsync(claim);
                return reconciled;
            }

            await ReleaseSubscriptionClaimAsync(claim);
            throw MapProviderStatus("CreateSubscription", ex.StatusCode, detail, true);
        }
        catch (ResponseDeserializationException ex)
        {
            if (IsSuccess(ex.StatusCode))
            {
                return await SettleSubscriptionUnknownAsync(claim, ex);
            }

            _logger.LogError(ex, "Maxio CreateSubscription returned an unreadable error body for correlation {CorrelationId}.", CorrelationId);
            await ReleaseSubscriptionClaimAsync(claim);
            throw MapDeserialization("CreateSubscription", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio CreateSubscription timed out for correlation {CorrelationId}.", CorrelationId);
            return await SettleSubscriptionUnknownAsync(claim, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio CreateSubscription connection failed for correlation {CorrelationId}.", CorrelationId);
            return await SettleSubscriptionUnknownAsync(claim, ex);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "Maxio CreateSubscription was canceled; reconciling outcome for correlation {CorrelationId}.", CorrelationId);
            return await SettleSubscriptionUnknownAsync(claim, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio CreateSubscription credentials unavailable for correlation {CorrelationId}.", CorrelationId);
            await ReleaseSubscriptionClaimAsync(claim);
            throw new SubscriptionBillingException(502, "Billing provider is unavailable.");
        }
    }

    private async Task<MaxioSubscription> SettleSubscriptionUnknownAsync(MaxioSubscriptionClaim claim, Exception? exception)
    {
        MaxioSubscription? found;
        try
        {
            using var cts = new CancellationTokenSource(ReconcileBudget);
            found = await FindSubscriptionAsync(claim.Reference, cts.Token);
        }
        catch (Exception ex)
        {
            claim.State = MaxioClaimState.Unknown;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await TrySaveClaimAsync(claim);
            _logger.LogError(ex, "Maxio CreateSubscription outcome could not be settled for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(503, "The billing provider outcome is unknown. Please retry; the request will be reconciled.");
        }

        if (found is not null)
        {
            claim.MaxioSubscriptionId = found.Id;
            claim.State = MaxioClaimState.Settled;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await TrySaveClaimAsync(claim);
            _logger.LogInformation("Maxio CreateSubscription reconciled for correlation {CorrelationId}.", CorrelationId);
            return found;
        }

        await ReleaseSubscriptionClaimAsync(claim);
        _logger.LogError(exception, "Maxio CreateSubscription did not land after reconciliation for correlation {CorrelationId}.", CorrelationId);
        throw new SubscriptionBillingException(502, "The billing provider connection failed and the subscription was not created. Please retry.");
    }

    private async Task<MaxioSubscription?> TryFindSubscriptionQuietlyAsync(string reference)
    {
        try
        {
            using var cts = new CancellationTokenSource(ReconcileBudget);
            return await FindSubscriptionAsync(reference, cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Maxio subscription reconciliation read failed for correlation {CorrelationId}.", CorrelationId);
            return null;
        }
    }

    private async Task ReleaseSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        try
        {
            _db.MaxioSubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to release Maxio subscription claim for correlation {CorrelationId}.", CorrelationId);
        }
    }

    private async Task TrySaveClaimAsync(MaxioCustomerLink claim)
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist Maxio customer claim state for correlation {CorrelationId}.", CorrelationId);
        }
    }

    private async Task TrySaveClaimAsync(MaxioSubscriptionClaim claim)
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist Maxio subscription claim state for correlation {CorrelationId}.", CorrelationId);
        }
    }

    private async Task<int?> ReadCustomerByReferenceAsync(string reference, CancellationToken token)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token);
            var id = response?.Customer?.Id;
            if (!id.HasValue)
            {
                throw new SubscriptionBillingException(502, "The billing provider returned an incomplete customer response.");
            }

            return id.Value;
        }
        catch (ApiException<RawError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            _logger.LogWarning("Maxio ReadCustomerByReference rejected with HTTP {StatusCode} for correlation {CorrelationId}.",
                (int)ex.StatusCode, CorrelationId);
            throw MapProviderStatus("ReadCustomerByReference", ex.StatusCode, SafeRaw(ex.Error), false);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference returned an unreadable body for correlation {CorrelationId}.", CorrelationId);
            throw MapDeserialization("ReadCustomerByReference", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference timed out for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(504, "The billing provider did not respond within the request time limit.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference connection failed for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(503, "Billing provider is unavailable.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio ReadCustomerByReference credentials unavailable for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(502, "Billing provider is unavailable.");
        }
    }

    private async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken token)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: token);
            return response?.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound || ex.Error.TryGetNoContent(out _))
            {
                return null;
            }

            var detail = ex.Error.Match(
                onNoContent: _ => (string?)null,
                otherwise: raw => SafeRaw(raw));
            _logger.LogWarning("Maxio FindSubscription rejected with HTTP {StatusCode} for correlation {CorrelationId}: {Detail}",
                (int)ex.StatusCode, CorrelationId, detail);
            throw MapProviderStatus("FindSubscription", ex.StatusCode, detail, false);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio FindSubscription returned an unreadable body for correlation {CorrelationId}.", CorrelationId);
            throw MapDeserialization("FindSubscription", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio FindSubscription timed out for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(504, "The billing provider did not respond within the request time limit.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio FindSubscription connection failed for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(503, "Billing provider is unavailable.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio FindSubscription credentials unavailable for correlation {CorrelationId}.", CorrelationId);
            throw new SubscriptionBillingException(502, "Billing provider is unavailable.");
        }
    }

    private SubscriptionBillingException MapProviderStatus(string operation, HttpStatusCode status, string? detail, bool passThroughClientErrors)
    {
        var code = (int)status;
        if (code is 401 or 403)
        {
            _logger.LogError("Maxio {Operation} credentials rejected with HTTP {StatusCode} for correlation {CorrelationId}.",
                operation, code, CorrelationId);
            return new SubscriptionBillingException(502, "Billing provider is unavailable.");
        }

        if (code == 429)
        {
            _logger.LogWarning("Maxio {Operation} rate limited for correlation {CorrelationId}.", operation, CorrelationId);
            return new SubscriptionBillingException(503, "Billing provider is temporarily unavailable.");
        }

        if (passThroughClientErrors && code is >= 400 and < 500)
        {
            var message = string.IsNullOrWhiteSpace(detail)
                ? $"Billing provider rejected the request (HTTP {code})."
                : Truncate(detail, MaxErrorLength);
            return new SubscriptionBillingException(code, message);
        }

        _logger.LogError("Maxio {Operation} failed with HTTP {StatusCode} for correlation {CorrelationId}.",
            operation, code, CorrelationId);
        return new SubscriptionBillingException(502, "Billing provider is unavailable.");
    }

    private SubscriptionBillingException MapDeserialization(string operation, ResponseDeserializationException ex)
    {
        if (IsSuccess(ex.StatusCode))
        {
            return new SubscriptionBillingException(502, "Billing provider returned a response that could not be processed.");
        }

        var code = (int)ex.StatusCode;
        if (code is 429)
        {
            return new SubscriptionBillingException(503, "Billing provider is temporarily unavailable.");
        }

        if (code is >= 400 and < 500)
        {
            return new SubscriptionBillingException(code, $"Billing provider rejected the request (HTTP {code}).");
        }

        return new SubscriptionBillingException(502, "Billing provider is unavailable.");
    }

    private static bool IsSuccess(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is >= 200 and < 300;
    }

    private static (string FirstName, string LastName, string Email) BuildCustomerProfile(string userId)
    {
        var email = userId.Contains('@') ? userId : $"{userId}@eshop.local";
        var localPart = email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? parts[0] : "eShop";
        var lastName = parts.Length > 1 ? parts[^1] : "Customer";
        return (firstName, lastName, email);
    }

    private static string BuildSubscriptionReference(string userId, string productHandle)
    {
        var bytes = Encoding.UTF8.GetBytes($"{userId}|{productHandle}");
        var hash = SHA256.HashData(bytes);
        return "eshop-sub-" + Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    private static SubscriptionPlanDto MapPlan(Product product)
    {
        return new SubscriptionPlanDto
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit?.Value,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            ProductPricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId
        };
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, Product? knownProduct = null)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle ?? knownProduct?.Handle,
            PlanName = subscription.Product?.Name ?? knownProduct?.Name,
            PriceInCents = subscription.ProductPriceInCents ?? knownProduct?.PriceInCents,
            State = subscription.State?.Value,
            NextBillingDate = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CustomerId = subscription.Customer?.Id,
            ProductPricePointId = subscription.ProductPricePointId
        };
    }

    private static string? ExtractCustomerError(CustomerErrorResponseModel model)
    {
        if (model.Errors is null)
        {
            return null;
        }

        return model.Errors.Match(
            onCustomerError: customerError => customerError.Customer,
            onListOfString: errors => string.Join("; ", errors),
            otherwise: _ => null);
    }

    private static string? SafeRaw(RawError raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw.ReadAsString());
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                return root.GetString();
            }

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("errors", out var errors))
            {
                return null;
            }

            if (errors.ValueKind == JsonValueKind.String)
            {
                return errors.GetString();
            }

            if (errors.ValueKind == JsonValueKind.Array)
            {
                var messages = errors.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
                return messages.Count > 0 ? string.Join("; ", messages) : null;
            }

            if (errors.ValueKind == JsonValueKind.Object &&
                errors.TryGetProperty("customer", out var customer) &&
                customer.ValueKind == JsonValueKind.String)
            {
                return customer.GetString();
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
