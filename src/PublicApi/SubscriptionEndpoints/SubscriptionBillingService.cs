using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingService
{
    private const int ProductsPerPage = 200;
    private const int MaximumProductPages = 50;
    private const int MaximumReconciliationBatchSize = 100;
    private static readonly TimeSpan ReconciliationTimeout = TimeSpan.FromSeconds(5);

    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioBillingSettings _settings;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        AppIdentityDbContext db,
        UserManager<ApplicationUser> userManager,
        MaxioAdvancedBillingClient client,
        MaxioBillingSettings settings,
        ILogger<SubscriptionBillingService> logger)
    {
        _db = db;
        _userManager = userManager;
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var hasMore = false;

        for (var page = 1; page <= MaximumProductPages; page++)
        {
            IReadOnlyList<ProductResponse> response;
            try
            {
                response = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{_settings.ProductFamilyHandle}",
                        Page = page,
                        PerPage = ProductsPerPage,
                        IncludeArchived = false
                    },
                    cancellationToken: cancellationToken);
            }
            catch (SdkException exception)
            {
                LogProviderFailure("ListProductsForProductFamily", exception);
                throw ProviderUnavailable();
            }

            foreach (var item in response)
            {
                var product = item?.Product;
                if (product?.Handle is null || product.Name is null || product.PriceInCents is null ||
                    product.Interval is null || product.IntervalUnit is null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlanDto(
                    product.Handle,
                    product.Name,
                    product.PriceInCents.Value,
                    product.Interval.Value,
                    product.IntervalUnit.ToString()));
            }

            if (response.Count < ProductsPerPage)
            {
                break;
            }

            if (page == MaximumProductPages)
            {
                hasMore = true;
            }
        }

        return new SubscriptionPlansResponse(
            plans.OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            hasMore);
    }

    public async Task<SubscribeResponse> SubscribeAsync(
        string userId,
        string productHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.BadRequest, "A productHandle is required.");
        }

        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.Plans.SingleOrDefault(candidate =>
            string.Equals(candidate.Handle, productHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.BadRequest,
                "The selected plan is not available in the configured product family.");
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.Unauthorized,
                "The authenticated account could not be found.");
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new SubscriptionBillingException((int)HttpStatusCode.UnprocessableEntity,
                "The account needs an email address before it can subscribe.");
        }

        var customer = await EnsureCustomerAsync(user.Id, email, cancellationToken);
        var claimId = GetSubscriptionClaimId(user.Id, productHandle);
        var subscriptionReference = $"eshop-subscription-{claimId}";
        var (claim, isOwner) = await ClaimSubscriptionAsync(
            user.Id,
            productHandle,
            claimId,
            subscriptionReference,
            cancellationToken);

        if (!isOwner)
        {
            var existing = await TryFindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is null)
            {
                await MarkSubscriptionUnknownAsync(claim);
                return new SubscribeResponse(true, null);
            }

            if (existing.Id is not int existingId)
            {
                await MarkSubscriptionUnknownAsync(claim);
                return new SubscribeResponse(true, null);
            }

            await MarkSubscriptionResolvedAsync(claim, existingId);
            return new SubscribeResponse(false, ToSummary(existing, plan));
        }

        Subscription existingSubscription;
        var createAttempted = false;
        try
        {
            var found = await FindSubscriptionOrNullAsync(subscriptionReference, cancellationToken);
            if (found is not null)
            {
                existingSubscription = found;
            }
            else
            {
                createAttempted = true;
                existingSubscription = await CreateSubscriptionAsync(
                    customer.Id, plan, subscriptionReference, cancellationToken);
            }
        }
        catch (SubscriptionBillingException exception)
        {
            if (!createAttempted || IsDefinitiveRejection((HttpStatusCode)exception.StatusCode))
            {
                await DeleteSubscriptionClaimAsync(claim);
                throw;
            }

            var reconciled = await ReconcileSubscriptionAsync(subscriptionReference);
            if (reconciled?.Id is int reconciledId)
            {
                await MarkSubscriptionResolvedAsync(claim, reconciledId);
                return new SubscribeResponse(false, ToSummary(reconciled, plan));
            }

            await MarkSubscriptionUnknownAsync(claim);
            return new SubscribeResponse(true, null);
        }
        catch (OperationCanceledException)
        {
            var reconciled = await ReconcileSubscriptionAsync(subscriptionReference);
            if (reconciled?.Id is int reconciledId)
            {
                await MarkSubscriptionResolvedAsync(claim, reconciledId);
                return new SubscribeResponse(false, ToSummary(reconciled, plan));
            }

            await MarkSubscriptionUnknownAsync(claim);
            throw;
        }
        catch (SdkException exception)
        {
            LogProviderFailure("CreateSubscription", exception, user.Id);
            var reconciled = await ReconcileSubscriptionAsync(subscriptionReference);
            if (reconciled?.Id is int reconciledId)
            {
                await MarkSubscriptionResolvedAsync(claim, reconciledId);
                return new SubscribeResponse(false, ToSummary(reconciled, plan));
            }

            await MarkSubscriptionUnknownAsync(claim);
            return new SubscribeResponse(true, null);
        }

        if (existingSubscription.Id is not int subscriptionId)
        {
            await MarkSubscriptionUnknownAsync(claim);
            var reconciled = await ReconcileSubscriptionAsync(subscriptionReference);
            if (reconciled?.Id is not int reconciledId)
            {
                return new SubscribeResponse(true, null);
            }

            existingSubscription = reconciled;
            subscriptionId = reconciledId;
        }

        await MarkSubscriptionResolvedAsync(claim, subscriptionId);
        return new SubscribeResponse(false, ToSummary(existingSubscription, plan));
    }

    public async Task<IReadOnlyList<SubscriptionSummaryDto>> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var customerReference = GetCustomerReference(userId);
        var mapping = await _db.MaxioCustomerMappings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);

        CustomerRecord? customer = null;
        if (mapping?.State == BillingClaimStates.Ready && mapping.MaxioCustomerId is int mappedId)
        {
            customer = new CustomerRecord(mappedId, customerReference);
        }
        else
        {
            customer = await FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (customer is null)
            {
                return Array.Empty<SubscriptionSummaryDto>();
            }

            await SaveDiscoveredCustomerAsync(userId, customer.Reference, customer.Id);
        }

        try
        {
            var response = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id },
                cancellationToken: cancellationToken);

            return response
                .Where(item => item?.Subscription is not null)
                .Select(item => ToSummary(item.Subscription!, null))
                .OrderByDescending(item => item.NextBillingDate)
                .ToArray();
        }
        catch (SdkException exception)
        {
            LogProviderFailure("ListCustomerSubscriptions", exception, userId);
            throw ProviderUnavailable();
        }
    }

    public async Task ReconcileOutstandingClaimsAsync(CancellationToken cancellationToken)
    {
        var customerMappings = await _db.MaxioCustomerMappings
            .Where(item => item.State != BillingClaimStates.Ready)
            .OrderBy(item => item.UpdatedAt)
            .Take(MaximumReconciliationBatchSize)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        foreach (var mapping in customerMappings)
        {
            var customer = await TryReconcileCustomerAsync(mapping.CustomerReference);
            if (customer is not null)
            {
                mapping.MaxioCustomerId = customer.Id;
                mapping.State = BillingClaimStates.Ready;
                mapping.UpdatedAt = DateTimeOffset.UtcNow;
                _db.Update(mapping);
                await _db.SaveChangesAsync(cancellationToken);
            }
            else if (mapping.State == BillingClaimStates.Pending)
            {
                mapping.State = BillingClaimStates.Unknown;
                mapping.UpdatedAt = DateTimeOffset.UtcNow;
                _db.Update(mapping);
                await _db.SaveChangesAsync(cancellationToken);
            }
        }

        var subscriptionClaims = await _db.MaxioSubscriptionClaims
            .Where(item => item.State != BillingClaimStates.Resolved)
            .OrderBy(item => item.UpdatedAt)
            .Take(MaximumReconciliationBatchSize)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        foreach (var claim in subscriptionClaims)
        {
            var subscription = await ReconcileSubscriptionAsync(claim.SubscriptionReference);
            if (subscription?.Id is int subscriptionId)
            {
                claim.MaxioSubscriptionId = subscriptionId;
                claim.State = BillingClaimStates.Resolved;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                _db.Update(claim);
                await _db.SaveChangesAsync(cancellationToken);
            }
            else if (claim.State == BillingClaimStates.Pending)
            {
                claim.State = BillingClaimStates.Unknown;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                _db.Update(claim);
                await _db.SaveChangesAsync(cancellationToken);
            }
        }
    }

    private async Task<CustomerRecord> EnsureCustomerAsync(
        string userId,
        string email,
        CancellationToken cancellationToken)
    {
        var reference = GetCustomerReference(userId);
        var (mapping, isOwner) = await ClaimCustomerAsync(userId, reference, cancellationToken);

        if (!isOwner)
        {
            if (mapping.State == BillingClaimStates.Ready && mapping.MaxioCustomerId is int existingId)
            {
                return new CustomerRecord(existingId, reference);
            }

            var reconciled = await TryReconcileCustomerAsync(reference);
            if (reconciled is not null)
            {
                await MarkCustomerReadyAsync(mapping, reconciled.Id);
                return reconciled;
            }

            await MarkCustomerUnknownAsync(mapping);
            throw SubscriptionInProgress();
        }

        CustomerRecord? found;
        try
        {
            found = await FindCustomerByReferenceAsync(reference, cancellationToken);
        }
        catch (Exception exception) when (exception is SubscriptionBillingException or OperationCanceledException)
        {
            await DeleteCustomerClaimAsync(mapping);
            throw;
        }

        if (found is not null)
        {
            await MarkCustomerReadyAsync(mapping, found.Id);
            return found;
        }

        try
        {
            var createdResponse = await _client.Customers.CreateCustomer(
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
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            var createdCustomer = createdResponse.Customer;
            if (createdCustomer?.Id is not int customerId ||
                !string.Equals(createdCustomer.Reference, reference, StringComparison.Ordinal))
            {
                var reconciled = await ReconcileCustomerAsync(reference);
                if (reconciled is null)
                {
                    await MarkCustomerUnknownAsync(mapping);
                    throw SubscriptionInProgress();
                }

                await MarkCustomerReadyAsync(mapping, reconciled.Id);
                return reconciled;
            }

            await MarkCustomerReadyAsync(mapping, customerId);
            return new CustomerRecord(customerId, reference);
        }
        catch (SubscriptionBillingException)
        {
            await MarkCustomerUnknownAsync(mapping);
            throw;
        }
        catch (OperationCanceledException)
        {
            var reconciled = await ReconcileCustomerAsync(reference);
            if (reconciled is not null)
            {
                await MarkCustomerReadyAsync(mapping, reconciled.Id);
                return reconciled;
            }

            await MarkCustomerUnknownAsync(mapping);
            throw;
        }
        catch (ApiException exception)
        {
            LogProviderFailure("CreateCustomer", exception, userId);
            if (IsDefinitiveRejection(exception.StatusCode))
            {
                await DeleteCustomerClaimAsync(mapping);
                throw new SubscriptionBillingException(MapRejectionStatus(exception.StatusCode),
                    "Maxio could not create a billing customer for this account.");
            }

            var reconciled = await ReconcileCustomerAsync(reference);
            if (reconciled is not null)
            {
                await MarkCustomerReadyAsync(mapping, reconciled.Id);
                return reconciled;
            }

            await MarkCustomerUnknownAsync(mapping);
            throw SubscriptionInProgress();
        }
        catch (SdkException exception)
        {
            LogProviderFailure("CreateCustomer", exception, userId);
            var reconciled = await ReconcileCustomerAsync(reference);
            if (reconciled is not null)
            {
                await MarkCustomerReadyAsync(mapping, reconciled.Id);
                return reconciled;
            }

            await MarkCustomerUnknownAsync(mapping);
            throw SubscriptionInProgress();
        }
    }

    private async Task<CustomerRecord?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);

            return ReadCustomerRecord(response.Customer, reference);
        }
        catch (ApiException<RawError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException exception)
        {
            LogProviderFailure("ReadCustomerByReference", exception);
            throw ProviderUnavailable();
        }
    }

    private async Task<CustomerRecord?> TryReconcileCustomerAsync(string reference)
    {
        try
        {
            return await ReconcileCustomerAsync(reference);
        }
        catch (Exception exception) when (exception is SdkException or SubscriptionBillingException or OperationCanceledException)
        {
            LogProviderFailure("ReadCustomerByReference", exception);
            return null;
        }
    }

    private async Task<CustomerRecord?> ReconcileCustomerAsync(string reference)
    {
        using var timeout = new CancellationTokenSource(ReconciliationTimeout);
        return await FindCustomerByReferenceAsync(reference, timeout.Token);
    }

    private async Task<Subscription?> FindSubscriptionOrNullAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription ?? throw ProviderUnavailable();
        }
        catch (ApiException<FindSubscriptionError> exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException exception)
        {
            LogProviderFailure("FindSubscription", exception);
            throw ProviderUnavailable();
        }
    }

    private async Task<Subscription?> TryFindSubscriptionAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            return await FindSubscriptionOrNullAsync(reference, cancellationToken);
        }
        catch (SdkException)
        {
            return null;
        }
        catch (SubscriptionBillingException)
        {
            return null;
        }
    }

    private async Task<Subscription?> ReconcileSubscriptionAsync(string reference)
    {
        using var timeout = new CancellationTokenSource(ReconciliationTimeout);
        return await TryFindSubscriptionAsync(reference, timeout.Token);
    }

    private async Task<Subscription> CreateSubscriptionAsync(
        int customerId,
        SubscriptionPlanDto plan,
        string reference,
        CancellationToken cancellationToken)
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
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = CollectionMethod.Remittance,
                            Reference = reference
                        }
                    }
                },
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            return response.Subscription ?? throw ProviderUnavailable();
        }
        catch (ApiException<CreateSubscriptionError> exception) when (IsDefinitiveRejection(exception.StatusCode))
        {
            LogProviderFailure("CreateSubscription", exception);
            throw new SubscriptionBillingException(MapRejectionStatus(exception.StatusCode),
                "Maxio declined the subscription request.");
        }
        catch (ResponseDeserializationException exception) when (IsDefinitiveRejection(exception.StatusCode))
        {
            LogProviderFailure("CreateSubscription", exception);
            throw new SubscriptionBillingException(MapRejectionStatus(exception.StatusCode),
                "Maxio declined the subscription request.");
        }
    }

    private async Task<(MaxioCustomerMapping Mapping, bool IsOwner)> ClaimCustomerAsync(
        string userId,
        string reference,
        CancellationToken cancellationToken)
    {
        var mapping = new MaxioCustomerMapping
        {
            UserId = userId,
            CustomerReference = reference,
            State = BillingClaimStates.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        try
        {
            _db.MaxioCustomerMappings.Add(mapping);
            await _db.SaveChangesAsync(cancellationToken);
            return (mapping, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(mapping).State = EntityState.Detached;
            var existing = await _db.MaxioCustomerMappings.AsNoTracking()
                .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task<(MaxioSubscriptionClaim Claim, bool IsOwner)> ClaimSubscriptionAsync(
        string userId,
        string productHandle,
        string claimId,
        string reference,
        CancellationToken cancellationToken)
    {
        var claim = new MaxioSubscriptionClaim
        {
            ClaimId = claimId,
            UserId = userId,
            ProductHandle = productHandle,
            SubscriptionReference = reference,
            State = BillingClaimStates.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        try
        {
            _db.MaxioSubscriptionClaims.Add(claim);
            await _db.SaveChangesAsync(cancellationToken);
            return (claim, true);
        }
        catch (Exception exception) when (exception is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.MaxioSubscriptionClaims.AsNoTracking()
                .SingleOrDefaultAsync(item => item.ClaimId == claimId, cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    private async Task MarkCustomerReadyAsync(MaxioCustomerMapping mapping, int customerId)
    {
        mapping.MaxioCustomerId = customerId;
        mapping.State = BillingClaimStates.Ready;
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        _db.Update(mapping);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkCustomerUnknownAsync(MaxioCustomerMapping mapping)
    {
        mapping.State = BillingClaimStates.Unknown;
        mapping.UpdatedAt = DateTimeOffset.UtcNow;
        _db.Update(mapping);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task DeleteCustomerClaimAsync(MaxioCustomerMapping mapping)
    {
        _db.Remove(mapping);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkSubscriptionResolvedAsync(MaxioSubscriptionClaim claim, int subscriptionId)
    {
        claim.MaxioSubscriptionId = subscriptionId;
        claim.State = BillingClaimStates.Resolved;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        _db.Update(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkSubscriptionUnknownAsync(MaxioSubscriptionClaim claim)
    {
        claim.State = BillingClaimStates.Unknown;
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        _db.Update(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task DeleteSubscriptionClaimAsync(MaxioSubscriptionClaim claim)
    {
        _db.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SaveDiscoveredCustomerAsync(string userId, string reference, int customerId)
    {
        var existing = await _db.MaxioCustomerMappings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.UserId == userId, CancellationToken.None);
        if (existing is not null)
        {
            await MarkCustomerReadyAsync(existing, customerId);
            return;
        }

        var (mapping, isOwner) = await ClaimCustomerAsync(userId, reference, CancellationToken.None);
        if (isOwner || mapping.State != BillingClaimStates.Ready || mapping.MaxioCustomerId != customerId)
        {
            await MarkCustomerReadyAsync(mapping, customerId);
        }
    }

    private static CustomerRecord ReadCustomerRecord(Customer? customer, string expectedReference)
    {
        if (customer?.Id is not int customerId ||
            !string.Equals(customer.Reference, expectedReference, StringComparison.Ordinal))
        {
            throw ProviderUnavailable();
        }

        return new CustomerRecord(customerId, expectedReference);
    }

    private static SubscriptionSummaryDto ToSummary(Subscription subscription, SubscriptionPlanDto? fallbackPlan)
    {
        var product = subscription.Product;
        return new SubscriptionSummaryDto(
            subscription.Id,
            product?.Handle ?? fallbackPlan?.Handle,
            product?.Name ?? fallbackPlan?.Name,
            subscription.ProductPriceInCents ?? fallbackPlan?.PriceInCents,
            subscription.State?.ToString(),
            subscription.CurrentPeriodEndsAt);
    }

    private static string GetCustomerReference(string userId) => $"eshop-user-{userId}";

    private static string GetSubscriptionClaimId(string userId, string productHandle)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}\n{productHandle}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static bool IsDefinitiveRejection(HttpStatusCode statusCode) =>
        (int)statusCode is >= 400 and < 500 &&
        statusCode is not HttpStatusCode.RequestTimeout &&
        statusCode is not HttpStatusCode.Conflict &&
        (int)statusCode != 425 && (int)statusCode != 429;

    private static int MapRejectionStatus(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => (int)HttpStatusCode.BadGateway,
        _ => (int)statusCode
    };

    private void LogProviderFailure(string operation, Exception exception, string? userId = null)
    {
        var statusCode = exception is ApiException apiException ? (int)apiException.StatusCode : (int?)null;
        _logger.LogWarning(
            "Maxio operation {Operation} failed with status {StatusCode}; trace {TraceId}; user {UserKey}",
            operation,
            statusCode,
            Activity.Current?.Id,
            userId);
    }

    private static SubscriptionBillingException ProviderUnavailable() =>
        new((int)HttpStatusCode.BadGateway, "The billing provider could not complete this request.");

    private static SubscriptionBillingException SubscriptionInProgress() =>
        new((int)HttpStatusCode.Conflict,
            "A billing request for this account is still being resolved. Retry after a short wait.");

    private sealed record CustomerRecord(int Id, string Reference);
}
