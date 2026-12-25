using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class SubscriptionService
{
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    private readonly IMaxioAdvancedBillingClient _maxio;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SubscriptionRequestLock _requestLock;
    private readonly AppIdentityDbContext _identityDbContext;
    private readonly IHttpContextAccessor _httpContextAccessor;

    internal SubscriptionService(
        IMaxioAdvancedBillingClient maxio,
        UserManager<ApplicationUser> userManager,
        SubscriptionRequestLock requestLock,
        AppIdentityDbContext identityDbContext,
        IHttpContextAccessor httpContextAccessor)
    {
        _maxio = maxio;
        _userManager = userManager;
        _requestLock = requestLock;
        _identityDbContext = identityDbContext;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var currency = await _maxio.GetSiteCurrencyAsync(cancellationToken);
        var products = await _maxio.GetProductsAsync(cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null &&
                !product.RequireCreditCard &&
                !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => new SubscriptionPlan(
                product.Handle!,
                product.Name ?? product.Handle!,
                product.PriceInCents,
                currency,
                product.Interval,
                product.IntervalUnit ?? string.Empty,
                product.RequireCreditCard))
            .ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(
        CancellationToken cancellationToken)
    {
        var user = await FindCallerAsync();
        var customerReference = CustomerReference(user.Id);
        var customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var siteCurrency = await _maxio.GetSiteCurrencyAsync(cancellationToken);
        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(subscription => ToDetails(subscription, siteCurrency)).ToArray();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        SubscribeRequest request,
        CancellationToken cancellationToken)
    {
        var user = await FindCallerAsync();
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            throw new ArgumentException("A productHandle is required.", nameof(request));
        }

        await using (var requestLease = await _requestLock.AcquireAsync(
            user.Id,
            _identityDbContext,
            cancellationToken))
        {
            var plans = await GetPlansAsync(cancellationToken);
            var plan = plans.FirstOrDefault(candidate =>
                string.Equals(candidate.Handle, request.ProductHandle.Trim(), StringComparison.OrdinalIgnoreCase));
            if (plan is null)
            {
                throw new SubscriptionPlanNotFoundException();
            }
            if (plan.RequiresPaymentMethod)
            {
                throw new SubscriptionPaymentMethodRequiredException();
            }

            var customerReference = CustomerReference(user.Id);
            var customer = await GetOrCreateCustomerAsync(user, customerReference, request, cancellationToken);
            var subscriptionReference = SubscriptionReference(user.Id, plan.Handle);

            var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                EnsureSubscriptionBelongsToCustomer(existing, customer.Id);
                await requestLease.CompleteAsync(cancellationToken);
                return new SubscribeResult(ToDetails(existing, plan.Currency), Created: false);
            }

            var customerSubscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var currentSubscription = customerSubscriptions.FirstOrDefault(subscription =>
                !EndedStates.Contains(subscription.State ?? string.Empty));
            if (currentSubscription is not null)
            {
                throw new SubscriptionConflictException(
                    "This account already has a subscription. Review it in your account before starting another plan.");
            }

            try
            {
                var created = await _maxio.CreateSubscriptionAsync(
                    plan.Handle,
                    customer.Id,
                    subscriptionReference,
                    await _maxio.GetNoCardCollectionMethodAsync(cancellationToken),
                    cancellationToken);
                await requestLease.CompleteAsync(cancellationToken);
                return new SubscribeResult(ToDetails(created, plan.Currency), Created: true);
            }
            catch (MaxioApiException exception) when ((int)exception.StatusCode == 422)
            {
                // Recover if the create reached Maxio but the response was lost, or another
                // request with this stable reference won the race.
                var recovered = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (recovered is not null)
                {
                    EnsureSubscriptionBelongsToCustomer(recovered, customer.Id);
                    await requestLease.CompleteAsync(cancellationToken);
                    return new SubscribeResult(ToDetails(recovered, plan.Currency), Created: false);
                }

                throw;
            }
        }
    }

    private async Task<ApplicationUser> FindCallerAsync()
    {
        var principal = _httpContextAccessor.HttpContext?.User
            ?? throw new InvalidOperationException("An authenticated user context is required.");
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new InvalidOperationException("The authenticated token does not contain a user name.");
        }

        var user = await _userManager.FindByNameAsync(userName);
        return user ?? throw new InvalidOperationException("The authenticated user no longer exists.");
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(
        ApplicationUser user,
        string reference,
        SubscribeRequest request,
        CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new InvalidOperationException("The authenticated account needs an email address before subscribing.");
        }

        var defaults = NameFromIdentity(user.UserName, user.Email);
        var firstName = string.IsNullOrWhiteSpace(request.FirstName) ? defaults.First : request.FirstName.Trim();
        var lastName = string.IsNullOrWhiteSpace(request.LastName) ? defaults.Last : request.LastName.Trim();
        var customer = new MaxioCreateCustomer
        {
            FirstName = firstName,
            LastName = lastName,
            Email = user.Email,
            Reference = reference
        };

        try
        {
            return await _maxio.CreateCustomerAsync(customer, cancellationToken);
        }
        catch (MaxioApiException exception) when ((int)exception.StatusCode == 422)
        {
            // Maxio enforces uniqueness on customer.reference. A concurrent create can
            // therefore be resolved by looking up the reference we just attempted.
            var concurrentCustomer = await _maxio.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (concurrentCustomer is null)
            {
                throw;
            }
            return concurrentCustomer;
        }
    }

    private static (string First, string Last) NameFromIdentity(string? userName, string email)
    {
        var candidate = !string.IsNullOrWhiteSpace(userName) && !userName.Contains('@')
            ? userName.Trim()
            : email.Split('@', 2)[0];
        var parts = candidate.Split(new[] { ' ', '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => ("eShop", "Customer"),
            1 => (parts[0], "Customer"),
            _ => (parts[0], string.Join(' ', parts.Skip(1)))
        };
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription, string fallbackCurrency)
    {
        var product = subscription.Product;
        return new SubscriptionDetails(
            subscription.Id,
            product?.Handle ?? string.Empty,
            product?.Name ?? product?.Handle ?? "Subscription",
            subscription.ProductPriceInCents,
            subscription.Currency ?? fallbackCurrency,
            subscription.State ?? "unknown",
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt);
    }

    private static void EnsureSubscriptionBelongsToCustomer(MaxioSubscription subscription, int customerId)
    {
        if (subscription.Customer is not null && subscription.Customer.Id != customerId)
        {
            throw new InvalidOperationException("Maxio returned a subscription linked to a different customer.");
        }
    }

    private static string CustomerReference(string userId) => StableReference("eshop-customer", userId);

    private static string SubscriptionReference(string userId, string productHandle) =>
        StableReference("eshop-subscription", $"{userId}:{productHandle.ToLowerInvariant()}");

    private static string StableReference(string prefix, string value)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        return $"{prefix}-{hash}";
    }
}

public sealed class SubscriptionRequestLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async ValueTask<SubscriptionRequestLease> AcquireAsync(
        string userId,
        AppIdentityDbContext identityDbContext,
        CancellationToken cancellationToken)
    {
        var semaphore = _locks.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken);
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
        try
        {
            if (identityDbContext.Database.IsSqlServer())
            {
                transaction = await identityDbContext.Database.BeginTransactionAsync(cancellationToken);
                await AcquireSqlServerApplicationLockAsync(identityDbContext, transaction, userId, cancellationToken);
            }

            return new SubscriptionRequestLease(semaphore, transaction);
        }
        catch
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
            semaphore.Release();
            throw;
        }
    }

    private static async Task AcquireSqlServerApplicationLockAsync(
        AppIdentityDbContext identityDbContext,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        string userId,
        CancellationToken cancellationToken)
    {
        await using var command = identityDbContext.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = "DECLARE @lockResult int; EXEC @lockResult = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 90000; SELECT @lockResult;";
        var resourceParameter = command.CreateParameter();
        resourceParameter.ParameterName = "@resource";
        resourceParameter.Value = "eshop-subscription-" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(userId))).ToLowerInvariant();
        command.Parameters.Add(resourceParameter);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is null || Convert.ToInt32(result) < 0)
        {
            throw new TimeoutException("Timed out waiting for the account subscription lock.");
        }
    }
}

public sealed class SubscriptionRequestLease : IAsyncDisposable
{
    private readonly SemaphoreSlim _semaphore;
    private readonly Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? _transaction;
    private bool _completed;

    internal SubscriptionRequestLease(
        SemaphoreSlim semaphore,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction)
    {
        _semaphore = semaphore;
        _transaction = transaction;
    }

    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        if (_transaction is not null)
        {
            await _transaction.CommitAsync(cancellationToken);
        }
        _completed = true;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_transaction is not null)
            {
                try
                {
                    if (!_completed)
                    {
                        await _transaction.RollbackAsync(CancellationToken.None);
                    }
                }
                finally
                {
                    await _transaction.DisposeAsync();
                }
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }
}

public sealed class SubscriptionPlanNotFoundException : Exception
{
}

public sealed class SubscriptionPaymentMethodRequiredException : Exception
{
}
