using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public sealed class MaxioSubscriptionService
{
    private const int ProductPageSize = 200;
    private const int ProductPageLimit = 10;
    private const int ReconciliationBatchSize = 25;
    private static readonly TimeSpan TotalRequestBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioBillingSettings _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext db,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioBillingSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _db = db;
        _userManager = userManager;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        var (plans, isPartial) = await LoadPlansAsync(budget.Token);
        return new SubscriptionPlansResponse(plans, isPartial);
    }

    public async Task<SubscribeResult> SubscribeAsync(string? userId, string? planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new SubscriptionIdentityException("The authenticated token does not contain a user identifier.");
        }

        if (string.IsNullOrWhiteSpace(planHandle) || !string.Equals(planHandle, planHandle.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidPlanHandleException("A plan handle is required.");
        }

        using var budget = CreateBudget(cancellationToken);
        var (plans, _) = await LoadPlansAsync(budget.Token);
        var plan = plans.FirstOrDefault(candidate => string.Equals(candidate.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new InvalidPlanHandleException("The requested plan is not currently offered.");
        }

        var customer = await EnsureCustomerAsync(userId, budget.Token);
        if (customer is null || customer.Id is null)
        {
            throw new MaxioProviderException("Maxio returned a customer without an identifier.");
        }
        var subscriptionReference = BuildSubscriptionReference(userId, planHandle);
        var claim = await _db.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            item => item.UserId == userId && item.PlanHandle == planHandle,
            budget.Token);

        var existingSubscription = await FindSubscriptionAsync(subscriptionReference, budget.Token);
        if (existingSubscription is not null)
        {
            var storedClaim = claim ?? new MaxioSubscriptionClaim
            {
                UserId = userId,
                PlanHandle = planHandle,
                SubscriptionReference = subscriptionReference,
                CreatedAt = DateTimeOffset.UtcNow
            };
            await CompleteSubscriptionClaimAsync(storedClaim, existingSubscription, budget.Token);
            return new SubscribeResult(MapSubscription(existingSubscription), WasCreated: false);
        }

        if (claim is not null)
        {
            throw new SubscriptionPendingException(subscriptionReference);
        }

        claim = new MaxioSubscriptionClaim
        {
            UserId = userId,
            PlanHandle = planHandle,
            SubscriptionReference = subscriptionReference,
            State = MaxioBillingClaimState.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.MaxioSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(budget.Token);
        }
        catch (Exception exception) when (IsDuplicateKeyConflict(exception))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var winner = await _db.MaxioSubscriptionClaims.SingleOrDefaultAsync(
                item => item.UserId == userId && item.PlanHandle == planHandle,
                budget.Token);
            if (winner is null)
            {
                throw;
            }

            var reconciled = await FindSubscriptionAsync(winner.SubscriptionReference, budget.Token);
            if (reconciled is not null)
            {
                await CompleteSubscriptionClaimAsync(winner, reconciled, budget.Token);
                return new SubscribeResult(MapSubscription(reconciled), WasCreated: false);
            }

            throw new SubscriptionPendingException(winner.SubscriptionReference);
        }

        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    PaymentCollectionMethod = CollectionMethod.Invoice,
                    CustomerId = customer.Id,
                    Reference = subscriptionReference
                }
            }
        };

        try
        {
            var result = await _client.Subscriptions.CreateSubscriptionAsResult(
                request,
                new RequestOptions { MaxRetries = 0 },
                budget.Token);

            if (result.TryGetResponse(out var response) && response.Subscription is not null)
            {
                await CompleteSubscriptionClaimAsync(claim, response.Subscription, budget.Token);
                return new SubscribeResult(MapSubscription(response.Subscription), WasCreated: true);
            }

            if ((int)result.StatusCode is >= 400 and < 500 && result.StatusCode != HttpStatusCode.Conflict)
            {
                await RemoveSubscriptionClaimAsync(claim, budget.Token);
                LogProviderRejection("CreateSubscription", result.StatusCode);
                throw new MaxioProviderRejectedException("Maxio rejected the subscription request.");
            }
        }
        catch (ApiException exception)
        {
            LogProviderException("CreateSubscription", exception);
        }
        catch (SdkConnectionException exception)
        {
            LogProviderTransportFailure("CreateSubscription", exception);
        }

        var recovered = await TryReconcileSubscriptionAsync(claim, budget.Token);
        if (recovered is not null)
        {
            return new SubscribeResult(MapSubscription(recovered), WasCreated: true);
        }

        throw new SubscriptionPendingException(subscriptionReference);
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(string? userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new SubscriptionIdentityException("The authenticated token does not contain a user identifier.");
        }

        using var budget = CreateBudget(cancellationToken);
        var reference = BuildCustomerReference(userId);
        var customer = await ReadCustomerByReferenceAsync(reference, budget.Token);
        if (customer is null)
        {
            var pending = await _db.MaxioCustomerLinks.AnyAsync(
                item => item.UserId == userId && item.State == MaxioBillingClaimState.Pending,
                budget.Token);
            if (pending)
            {
                throw new SubscriptionPendingException(reference);
            }

            return new MySubscriptionsResponse(Array.Empty<MySubscriptionDto>());
        }

        if (customer.Id is null)
        {
            throw new MaxioProviderException("Maxio returned a customer without an identifier.");
        }

        await PersistCustomerLinkAsync(userId, reference, customer.Id.Value, budget.Token);
        var result = await CallProviderAsync(
            "ListCustomerSubscriptions",
            token => _client.Customers.ListCustomerSubscriptionsAsResult(
                new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value },
                cancellationToken: token),
            budget.Token);

        if (!result.TryGetResponse(out var subscriptions))
        {
            LogProviderRejection("ListCustomerSubscriptions", result.StatusCode);
            throw new MaxioProviderException("Maxio could not load the account subscriptions.");
        }

        var mapped = subscriptions
            .Where(item => item.Subscription is not null)
            .Select(item => MapSubscription(item.Subscription!))
            .ToArray();
        return new MySubscriptionsResponse(mapped);
    }

    public async Task ReconcilePendingAsync(CancellationToken cancellationToken)
    {
        using var budget = CreateBudget(cancellationToken);
        var customerClaims = await _db.MaxioCustomerLinks
            .Where(item => item.State == MaxioBillingClaimState.Pending)
            .OrderBy(item => item.CreatedAt)
            .Take(ReconciliationBatchSize)
            .ToListAsync(budget.Token);

        foreach (var claim in customerClaims)
        {
            try
            {
                var customer = await ReadCustomerByReferenceAsync(claim.CustomerReference, budget.Token);
                if (customer?.Id is not null)
                {
                    claim.CustomerId = customer.Id.Value;
                    claim.State = MaxioBillingClaimState.Completed;
                    claim.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }
            catch (MaxioProviderException)
            {
                break;
            }
        }

        var subscriptionClaims = await _db.MaxioSubscriptionClaims
            .Where(item => item.State == MaxioBillingClaimState.Pending)
            .OrderBy(item => item.CreatedAt)
            .Take(ReconciliationBatchSize)
            .ToListAsync(budget.Token);

        foreach (var claim in subscriptionClaims)
        {
            try
            {
                var subscription = await FindSubscriptionAsync(claim.SubscriptionReference, budget.Token);
                if (subscription?.Id is not null)
                {
                    claim.SubscriptionId = subscription.Id.Value;
                    claim.State = MaxioBillingClaimState.Completed;
                    claim.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }
            catch (MaxioProviderException)
            {
                break;
            }
        }

        await _db.SaveChangesAsync(budget.Token);
    }

    private async Task<(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsPartial)> LoadPlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlanDto>();
        var productFamilyReference = "handle:" + _settings.ProductFamilyHandle;

        for (var page = 1; page <= ProductPageLimit; page++)
        {
            var products = await CallProviderAsync(
                "ListProductsForProductFamily",
                token => _client.ProductFamilies.ListProductsForProductFamilyAsResult(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = productFamilyReference,
                        Page = page,
                        PerPage = ProductPageSize,
                        IncludeArchived = false
                    },
                    cancellationToken: token),
                cancellationToken);

            if (!products.TryGetResponse(out var items))
            {
                LogProviderRejection("ListProductsForProductFamily", products.StatusCode);
                throw new MaxioProviderException("Maxio could not load subscription plans.");
            }

            foreach (var item in items)
            {
                var product = item.Product;
                if (product?.ArchivedAt is not null ||
                    string.IsNullOrWhiteSpace(product?.Handle) ||
                    string.IsNullOrWhiteSpace(product.Name) ||
                    product.PriceInCents is null ||
                    product.Interval is null ||
                    product.IntervalUnit is null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlanDto(
                    product.Handle,
                    product.Name,
                    product.Description,
                    product.PriceInCents.Value,
                    product.Interval.Value,
                    product.IntervalUnit.Value));
            }

            if (items.Count < ProductPageSize)
            {
                return (plans, false);
            }

            if (page == ProductPageLimit)
            {
                return (plans, true);
            }
        }

        return (plans, false);
    }

    private async Task<Customer?> EnsureCustomerAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(userId);
        var customer = await ReadCustomerByReferenceAsync(reference, cancellationToken);
        if (customer?.Id is not null)
        {
            await PersistCustomerLinkAsync(userId, reference, customer.Id.Value, cancellationToken);
            return customer;
        }

        var existingClaim = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        if (existingClaim is not null)
        {
            throw new SubscriptionPendingException(reference);
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            throw new SubscriptionIdentityException("The eShop account needs an email address before it can subscribe.");
        }

        var claim = new MaxioCustomerLink
        {
            CustomerReference = reference,
            UserId = userId,
            State = MaxioBillingClaimState.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.MaxioCustomerLinks.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (IsDuplicateKeyConflict(exception))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var winner = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
            if (winner is null)
            {
                throw;
            }

            customer = await ReadCustomerByReferenceAsync(reference, cancellationToken);
            if (customer?.Id is not null)
            {
                await PersistCustomerLinkAsync(userId, reference, customer.Id.Value, cancellationToken);
                return customer;
            }

            throw new SubscriptionPendingException(reference);
        }

        var (firstName, lastName) = GetCustomerName(user.UserName, user.Email);
        var request = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = firstName,
                    LastName = lastName,
                    Email = user.Email,
                    Reference = reference
                }
            }
        };

        try
        {
            var result = await _client.Customers.CreateCustomerAsResult(
                request,
                new RequestOptions { MaxRetries = 0 },
                cancellationToken);

            if (result.TryGetResponse(out var response) && response.Customer?.Id is not null)
            {
                claim.CustomerId = response.Customer.Id.Value;
                claim.State = MaxioBillingClaimState.Completed;
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(cancellationToken);
                return response.Customer;
            }

            if ((int)result.StatusCode is >= 400 and < 500 && result.StatusCode != HttpStatusCode.Conflict)
            {
                await RemoveCustomerClaimAsync(claim, cancellationToken);
                LogProviderRejection("CreateCustomer", result.StatusCode);
                throw new MaxioProviderRejectedException("Maxio rejected the customer request.");
            }
        }
        catch (ApiException exception)
        {
            LogProviderException("CreateCustomer", exception);
        }
        catch (SdkConnectionException exception)
        {
            LogProviderTransportFailure("CreateCustomer", exception);
        }

        var recovered = await ReadCustomerByReferenceAsync(reference, cancellationToken);
        if (recovered?.Id is not null)
        {
            await PersistCustomerLinkAsync(userId, reference, recovered.Id.Value, cancellationToken);
            return recovered;
        }

        throw new SubscriptionPendingException(reference);
    }

    private async Task<Customer?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await CallProviderAsync(
            "ReadCustomerByReference",
            token => _client.Customers.ReadCustomerByReferenceAsResult(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: token),
            cancellationToken);

        if (result.TryGetResponse(out var response))
        {
            return response.Customer;
        }

        if (result.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        LogProviderRejection("ReadCustomerByReference", result.StatusCode);
        throw new MaxioProviderException("Maxio could not verify the customer account.");
    }

    private async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await CallProviderAsync(
            "FindSubscription",
            token => _client.Subscriptions.FindSubscriptionAsResult(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: token),
            cancellationToken);

        if (result.TryGetResponse(out var response))
        {
            return response.Subscription;
        }

        if (result.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        LogProviderRejection("FindSubscription", result.StatusCode);
        throw new MaxioProviderException("Maxio could not verify the subscription.");
    }

    private async Task<Subscription?> TryReconcileSubscriptionAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        var subscription = await FindSubscriptionAsync(claim.SubscriptionReference, cancellationToken);
        if (subscription is not null)
        {
            await CompleteSubscriptionClaimAsync(claim, subscription, cancellationToken);
        }

        return subscription;
    }

    private async Task PersistCustomerLinkAsync(string userId, string reference, int customerId, CancellationToken cancellationToken)
    {
        var link = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        if (link is null)
        {
            link = new MaxioCustomerLink
            {
                CustomerReference = reference,
                UserId = userId,
                CreatedAt = DateTimeOffset.UtcNow
            };
            _db.MaxioCustomerLinks.Add(link);
        }

        link.CustomerId = customerId;
        link.State = MaxioBillingClaimState.Completed;
        link.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (IsDuplicateKeyConflict(exception))
        {
            _db.ChangeTracker.Clear();
            var persisted = await _db.MaxioCustomerLinks.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
            if (persisted is null)
            {
                throw;
            }

            persisted.CustomerId = customerId;
            persisted.State = MaxioBillingClaimState.Completed;
            persisted.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task CompleteSubscriptionClaimAsync(MaxioSubscriptionClaim claim, Subscription subscription, CancellationToken cancellationToken)
    {
        if (subscription.Id is null)
        {
            throw new MaxioProviderException("Maxio returned a subscription without an identifier.");
        }

        var existing = await _db.MaxioSubscriptionClaims.SingleOrDefaultAsync(
            item => item.UserId == claim.UserId && item.PlanHandle == claim.PlanHandle,
            cancellationToken);
        if (existing is null)
        {
            claim.SubscriptionId = subscription.Id.Value;
            claim.State = MaxioBillingClaimState.Completed;
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            _db.MaxioSubscriptionClaims.Add(claim);
        }
        else
        {
            existing.SubscriptionId = subscription.Id.Value;
            existing.SubscriptionReference = claim.SubscriptionReference;
            existing.State = MaxioBillingClaimState.Completed;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (IsDuplicateKeyConflict(exception))
        {
            _db.ChangeTracker.Clear();
            var persisted = await _db.MaxioSubscriptionClaims.SingleOrDefaultAsync(
                item => item.UserId == claim.UserId && item.PlanHandle == claim.PlanHandle,
                cancellationToken);
            if (persisted is null)
            {
                throw;
            }

            persisted.SubscriptionId = subscription.Id.Value;
            persisted.SubscriptionReference = claim.SubscriptionReference;
            persisted.State = MaxioBillingClaimState.Completed;
            persisted.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task RemoveCustomerClaimAsync(MaxioCustomerLink claim, CancellationToken cancellationToken)
    {
        _db.MaxioCustomerLinks.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task RemoveSubscriptionClaimAsync(MaxioSubscriptionClaim claim, CancellationToken cancellationToken)
    {
        _db.MaxioSubscriptionClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task<T> CallProviderAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call(cancellationToken);
        }
        catch (ApiException exception)
        {
            LogProviderException(operation, exception);
            throw new MaxioProviderException("Maxio billing is temporarily unavailable.", exception);
        }
        catch (SdkException exception)
        {
            LogProviderTransportFailure(operation, exception);
            throw new MaxioProviderException("Maxio billing is temporarily unavailable.", exception);
        }
    }

    private void LogProviderException(string operation, ApiException exception)
    {
        _logger.LogWarning(
            "Maxio operation {Operation} returned HTTP {StatusCode}; trace {TraceId}",
            operation,
            (int)exception.StatusCode,
            GetTraceId());
    }

    private void LogProviderTransportFailure(string operation, SdkException exception)
    {
        _logger.LogWarning(
            "Maxio operation {Operation} failed with {FailureType}; trace {TraceId}",
            operation,
            exception.GetType().Name,
            GetTraceId());
    }

    private void LogProviderRejection(string operation, HttpStatusCode statusCode)
    {
        _logger.LogWarning(
            "Maxio operation {Operation} returned HTTP {StatusCode}; trace {TraceId}",
            operation,
            (int)statusCode,
            GetTraceId());
    }

    private string GetTraceId() =>
        System.Diagnostics.Activity.Current?.TraceId.ToString() ?? "unavailable";

    private static MySubscriptionDto MapSubscription(Subscription subscription) => new(
        subscription.Id,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        subscription.Currency,
        subscription.State?.Value,
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);

    private static string BuildCustomerReference(string userId) => "eshop-user-" + HashReference(userId);

    private static string BuildSubscriptionReference(string userId, string planHandle) =>
        "eshop-sub-" + HashReference(userId + ":" + planHandle);

    private static string HashReference(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    // EF InMemory reports duplicate primary keys as ArgumentException; relational providers use DbUpdateException.
    private static bool IsDuplicateKeyConflict(Exception exception) =>
        exception is DbUpdateException ||
        exception is ArgumentException argumentException &&
        argumentException.Message.StartsWith("An item with the same key has already been added.", StringComparison.Ordinal);

    private static (string FirstName, string LastName) GetCustomerName(string? userName, string email)
    {
        var namePart = (userName ?? email).Split('@', 2)[0];
        var pieces = Regex.Split(namePart, "[^\\p{L}\\p{N}]+", RegexOptions.CultureInvariant)
            .Where(piece => piece.Length > 0)
            .ToArray();
        return pieces.Length switch
        {
            0 => ("eShop", "Customer"),
            1 => (pieces[0], "Customer"),
            _ => (pieces[0], pieces[^1])
        };
    }

    private static CancellationTokenSource CreateBudget(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(TotalRequestBudget);
        return source;
    }
}

public abstract class SubscriptionFlowException : Exception
{
    protected SubscriptionFlowException(string message) : base(message) { }
    protected SubscriptionFlowException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class InvalidPlanHandleException : SubscriptionFlowException
{
    public InvalidPlanHandleException(string message) : base(message) { }
}

public sealed class SubscriptionIdentityException : SubscriptionFlowException
{
    public SubscriptionIdentityException(string message) : base(message) { }
}

public sealed class SubscriptionPendingException : SubscriptionFlowException
{
    public SubscriptionPendingException(string reference) : base("The billing request is still being reconciled.") => Reference = reference;
    public string Reference { get; }
}

public sealed class MaxioProviderException : SubscriptionFlowException
{
    public MaxioProviderException(string message) : base(message) { }
    public MaxioProviderException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class MaxioProviderRejectedException : SubscriptionFlowException
{
    public MaxioProviderRejectedException(string message) : base(message) { }
}
