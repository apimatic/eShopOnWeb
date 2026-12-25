using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeResult> SubscribeAsync(string userId, string productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<MySubscriptionDto>> ListMySubscriptionsAsync(string userId, CancellationToken cancellationToken);
}

public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly HashSet<string> TerminalSubscriptionStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };
    private static readonly TimeSpan ReservationLease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReservationPollInterval = TimeSpan.FromMilliseconds(400);
    private const int ReservationWaitAttempts = 75;

    private readonly IMaxioBillingClient _maxio;
    private readonly MaxioOptions _maxioOptions;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly CatalogContext _catalogContext;
    private readonly ILogger<SubscriptionBillingService> _logger;
    private readonly IHostEnvironment _hostEnvironment;
    private static readonly KeyedAsyncLock SubscriptionLocks = new();

    public SubscriptionBillingService(
        IMaxioBillingClient maxio,
        IOptions<MaxioOptions> maxioOptions,
        UserManager<ApplicationUser> userManager,
        CatalogContext catalogContext,
        ILogger<SubscriptionBillingService> logger,
        IHostEnvironment hostEnvironment)
    {
        _maxio = maxio;
        _maxioOptions = maxioOptions.Value;
        _userManager = userManager;
        _catalogContext = catalogContext;
        _logger = logger;
        _hostEnvironment = hostEnvironment;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var products = await _maxio.ListProductsAsync(_maxioOptions.ProductFamilyHandle, cancellationToken);
        return products
            .Where(product => product.ArchivedAt == null && !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => new SubscriptionPlanDto(
                product.Handle!,
                product.Name,
                product.Description,
                product.PriceInCents,
                product.PriceInCents / 100m,
                site.Currency,
                product.Interval,
                product.IntervalUnit))
            .ToArray();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userId, string productHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new SubscriptionNotFoundException("Choose a subscription plan.");
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
        {
            throw new SubscriptionAccountNotFoundException();
        }

        var site = await GetSiteAsync(cancellationToken);
        var plans = await _maxio.ListProductsAsync(_maxioOptions.ProductFamilyHandle, cancellationToken);
        var plan = plans.FirstOrDefault(product =>
            product.ArchivedAt == null && string.Equals(product.Handle, productHandle, StringComparison.Ordinal));
        if (plan?.Handle == null)
        {
            throw new SubscriptionNotFoundException("The selected plan is not available.");
        }

        var customerReference = GetCustomerReference(user.Id);
        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";

        await using var subscriptionLock = await SubscriptionLocks.AcquireAsync(
            $"{user.Id}:{plan.Handle}", cancellationToken);

        // Maxio is the source of truth. This check also repairs requests whose previous
        // response was interrupted after Maxio created the subscription.
        var currentSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var current = currentSubscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.Ordinal) &&
            !IsTerminal(subscription.State));
        if (current != null)
        {
            await PersistMappingAsync(user.Id, customer.Id, plan.Handle, current, cancellationToken);
            return new SubscribeResult(ToDto(current), Created: false);
        }

        for (var cycle = 0; cycle < 2; cycle++)
        {
            var reservation = await TryReserveAsync(user.Id, customer.Id, plan.Handle, cancellationToken);
            if (reservation == null)
            {
                var completed = await WaitForReservationAsync(user.Id, plan.Handle, cancellationToken);
                if (completed != null)
                {
                    return new SubscribeResult(ToDto(completed), Created: false);
                }

                continue;
            }

            try
            {
                var prior = await _maxio.FindSubscriptionByReferenceAsync(reservation.Reference!, cancellationToken);
                if (prior != null && !IsTerminal(prior.State))
                {
                    await CompleteReservationAsync(reservation, prior, cancellationToken);
                    return new SubscribeResult(ToDto(prior), Created: false);
                }

                if (prior != null)
                {
                    reservation.Attempt++;
                    reservation.Reference = GetSubscriptionReference(user.Id, plan.Handle, reservation.Attempt);
                    reservation.UpdatedAt = DateTimeOffset.UtcNow;
                    reservation.ConcurrencyToken = Guid.NewGuid();
                    await _catalogContext.SaveChangesAsync(cancellationToken);
                }

                var created = await _maxio.CreateSubscriptionAsync(
                    plan.Handle,
                    customer.Id,
                    reservation.Reference!,
                    collectionMethod,
                    cancellationToken);
                await CompleteReservationAsync(reservation, created, cancellationToken);
                return new SubscribeResult(ToDto(created), Created: true);
            }
            catch (Exception ex) when (ex is MaxioApiException || ex is HttpRequestException || ex is TaskCanceledException)
            {
                // A network failure can occur after Maxio accepted the request. Check its
                // reference before making a later request eligible to create another one.
                try
                {
                    var accepted = await _maxio.FindSubscriptionByReferenceAsync(reservation.Reference!, CancellationToken.None);
                    if (accepted != null && !IsTerminal(accepted.State))
                    {
                        await CompleteReservationAsync(reservation, accepted, CancellationToken.None);
                        return new SubscribeResult(ToDto(accepted), Created: false);
                    }
                }
                catch (Exception lookupException) when (lookupException is MaxioApiException || lookupException is HttpRequestException || lookupException is TaskCanceledException)
                {
                    _logger.LogWarning(lookupException, "Could not reconcile a Maxio subscription request by reference.");
                }

                await FailReservationAsync(reservation, CancellationToken.None);
                throw;
            }
        }

        throw new SubscriptionInProgressException();
    }

    public async Task<IReadOnlyList<MySubscriptionDto>> ListMySubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
        {
            throw new SubscriptionAccountNotFoundException();
        }

        await GetSiteAsync(cancellationToken);
        var customer = await _maxio.FindCustomerByReferenceAsync(GetCustomerReference(user.Id), cancellationToken);
        if (customer == null)
        {
            return Array.Empty<MySubscriptionDto>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(ToDto).ToArray();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string customerReference, CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        var email = user.Email ?? user.UserName;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new InvalidOperationException("The account needs an email address before it can subscribe.");
        }

        var (firstName, lastName) = GetCustomerName(email);
        try
        {
            return await _maxio.CreateCustomerAsync(firstName, lastName, email, customerReference, cancellationToken);
        }
        catch (MaxioApiException)
        {
            // The customer reference is unique in Maxio. If another API instance created
            // it after our lookup, use that customer instead of creating a second one.
            var createdElsewhere = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (createdElsewhere != null)
            {
                return createdElsewhere;
            }

            throw;
        }
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var site = await _maxio.GetSiteAsync(cancellationToken);
        if ((_hostEnvironment.IsDevelopment() || _hostEnvironment.IsEnvironment("Testing")) && site.Test != true)
        {
            throw new MaxioApiException(HttpStatusCode.Forbidden,
                "Development and test runtimes must use a Maxio test site.");
        }

        return site;
    }

    private async Task<MaxioSubscriptionMapping?> TryReserveAsync(
        string userId,
        long customerId,
        string productHandle,
        CancellationToken cancellationToken)
    {
        for (var retry = 0; retry < 3; retry++)
        {
            _catalogContext.ChangeTracker.Clear();
            var mapping = await _catalogContext.MaxioSubscriptionMappings.SingleOrDefaultAsync(
                item => item.UserId == userId && item.ProductHandle == productHandle,
                cancellationToken);
            var now = DateTimeOffset.UtcNow;

            if (mapping?.State == "pending" && mapping.LeaseExpiresAt > now)
            {
                return null;
            }

            if (mapping == null)
            {
                mapping = new MaxioSubscriptionMapping
                {
                    UserId = userId,
                    ProductHandle = productHandle,
                    MaxioCustomerId = customerId,
                    Attempt = 1,
                    Reference = GetSubscriptionReference(userId, productHandle, 1),
                    State = "pending",
                    UpdatedAt = now,
                    LeaseExpiresAt = now.Add(ReservationLease),
                    ConcurrencyToken = Guid.NewGuid()
                };
                _catalogContext.MaxioSubscriptionMappings.Add(mapping);
            }
            else
            {
                if (mapping.State != "failed" || string.IsNullOrWhiteSpace(mapping.Reference))
                {
                    mapping.Attempt = Math.Max(mapping.Attempt + 1, 1);
                    mapping.Reference = GetSubscriptionReference(userId, productHandle, mapping.Attempt);
                }

                mapping.MaxioCustomerId = customerId;
                mapping.State = "pending";
                mapping.UpdatedAt = now;
                mapping.LeaseExpiresAt = now.Add(ReservationLease);
                mapping.ConcurrencyToken = Guid.NewGuid();
            }

            try
            {
                await _catalogContext.SaveChangesAsync(cancellationToken);
                return mapping;
            }
            catch (DbUpdateConcurrencyException)
            {
                _catalogContext.ChangeTracker.Clear();
            }
            catch (DbUpdateException)
            {
                _catalogContext.ChangeTracker.Clear();
            }
        }

        return null;
    }

    private async Task<MaxioSubscription?> WaitForReservationAsync(string userId, string productHandle, CancellationToken cancellationToken)
    {
        for (var poll = 0; poll < ReservationWaitAttempts; poll++)
        {
            await Task.Delay(ReservationPollInterval, cancellationToken);
            _catalogContext.ChangeTracker.Clear();
            var mapping = await _catalogContext.MaxioSubscriptionMappings.AsNoTracking().SingleOrDefaultAsync(
                item => item.UserId == userId && item.ProductHandle == productHandle,
                cancellationToken);
            if (mapping == null)
            {
                return null;
            }

            if (mapping.MaxioSubscriptionId is long subscriptionId)
            {
                var subscription = await _maxio.GetSubscriptionAsync(subscriptionId, cancellationToken);
                if (subscription != null && !IsTerminal(subscription.State))
                {
                    return subscription;
                }
            }

            if (mapping.State != "pending" || mapping.LeaseExpiresAt <= DateTimeOffset.UtcNow)
            {
                return null;
            }
        }

        return null;
    }

    private async Task CompleteReservationAsync(MaxioSubscriptionMapping reservation, MaxioSubscription subscription, CancellationToken cancellationToken)
    {
        reservation.MaxioSubscriptionId = subscription.Id;
        reservation.State = subscription.State;
        reservation.Reference = subscription.Reference ?? reservation.Reference;
        reservation.UpdatedAt = DateTimeOffset.UtcNow;
        reservation.LeaseExpiresAt = null;
        reservation.ConcurrencyToken = Guid.NewGuid();
        try
        {
            await _catalogContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A parallel request may have observed the same Maxio enrollment and
            // completed this durable link first. Reconcile the row rather than
            // turning the already-created subscription into a failed API response.
            await PersistMappingAsync(
                reservation.UserId,
                reservation.MaxioCustomerId,
                reservation.ProductHandle,
                subscription,
                cancellationToken);
        }
    }

    private async Task FailReservationAsync(MaxioSubscriptionMapping reservation, CancellationToken cancellationToken)
    {
        _catalogContext.ChangeTracker.Clear();
        var current = await _catalogContext.MaxioSubscriptionMappings.SingleOrDefaultAsync(
            item => item.UserId == reservation.UserId && item.ProductHandle == reservation.ProductHandle,
            cancellationToken);
        if (current == null || current.ConcurrencyToken != reservation.ConcurrencyToken)
        {
            return;
        }

        current.State = "failed";
        current.UpdatedAt = DateTimeOffset.UtcNow;
        current.LeaseExpiresAt = null;
        current.ConcurrencyToken = Guid.NewGuid();
        await _catalogContext.SaveChangesAsync(cancellationToken);
    }

    private async Task PersistMappingAsync(string userId, long customerId, string productHandle, MaxioSubscription subscription, CancellationToken cancellationToken)
    {
        for (var retry = 0; retry < 3; retry++)
        {
            _catalogContext.ChangeTracker.Clear();
            var mapping = await _catalogContext.MaxioSubscriptionMappings.SingleOrDefaultAsync(
                item => item.UserId == userId && item.ProductHandle == productHandle,
                cancellationToken);
            if (mapping == null)
            {
                mapping = new MaxioSubscriptionMapping
                {
                    UserId = userId,
                    ProductHandle = productHandle,
                    Attempt = 1,
                    Reference = subscription.Reference,
                    MaxioCustomerId = customerId,
                    MaxioSubscriptionId = subscription.Id,
                    State = subscription.State,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    ConcurrencyToken = Guid.NewGuid()
                };
                _catalogContext.MaxioSubscriptionMappings.Add(mapping);
            }
            else
            {
                mapping.MaxioCustomerId = customerId;
                mapping.MaxioSubscriptionId = subscription.Id;
                mapping.Reference = subscription.Reference ?? mapping.Reference;
                mapping.State = subscription.State;
                mapping.UpdatedAt = DateTimeOffset.UtcNow;
                mapping.LeaseExpiresAt = null;
                mapping.ConcurrencyToken = Guid.NewGuid();
            }

            try
            {
                await _catalogContext.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                _catalogContext.ChangeTracker.Clear();
            }
            catch (DbUpdateException)
            {
                _catalogContext.ChangeTracker.Clear();
            }
        }

        _logger.LogError("Could not persist the Maxio subscription link for user {UserId} and plan {ProductHandle}.", userId, productHandle);
        throw new InvalidOperationException("The subscription was created but its account link could not be saved. Retry to refresh it from Maxio.");
    }

    private static bool IsTerminal(string state) => TerminalSubscriptionStates.Contains(state);

    private static MySubscriptionDto ToDto(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.Product?.Handle,
        subscription.Product?.Name ?? subscription.Product?.Handle ?? "Subscription",
        subscription.PriceInCents != 0 ? subscription.PriceInCents : subscription.Product?.PriceInCents ?? 0,
        subscription.Currency,
        subscription.State,
        subscription.CurrentPeriodEndsAt,
        subscription.NextAssessmentAt);

    private static (string FirstName, string LastName) GetCustomerName(string email)
    {
        var localPart = email.Split('@', 2)[0];
        var words = new string(localPart.Select(character => char.IsLetterOrDigit(character) ? character : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return ("eShop", "Shopper");
        }

        return (words[0], words.Length > 1 ? string.Join(' ', words.Skip(1)) : "Shopper");
    }

    private static string GetCustomerReference(string userId) => $"eshopweb-user-{HashUserId(userId)}";

    private static string GetSubscriptionReference(string userId, string productHandle, int attempt) =>
        $"eshopweb-sub-{HashUserId(userId)}:{productHandle}:{attempt}";

    private static string HashUserId(string userId) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId))).ToLowerInvariant();

    private sealed class KeyedAsyncLock
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

        public async ValueTask<IAsyncDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
        {
            var semaphore = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await semaphore.WaitAsync(cancellationToken);
            return new LockLease(semaphore);
        }

        private sealed class LockLease : IAsyncDisposable
        {
            private SemaphoreSlim? _semaphore;

            public LockLease(SemaphoreSlim semaphore) => _semaphore = semaphore;

            public ValueTask DisposeAsync()
            {
                Interlocked.Exchange(ref _semaphore, null)?.Release();
                return ValueTask.CompletedTask;
            }
        }
    }
}
