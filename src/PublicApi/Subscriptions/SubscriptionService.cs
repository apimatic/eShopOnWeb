using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionService
{
    private static readonly object InMemorySignupLock = new();

    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _identityDb;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext identityDb, ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _identityDb = identityDb;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var productsTask = _maxio.ListProductsAsync(cancellationToken);
        var siteTask = _maxio.ReadSiteAsync(cancellationToken);
        await Task.WhenAll(productsTask, siteTask);

        var currency = (await siteTask).Currency;
        return (await productsTask).Where(CanSubscribe).Select(plan => new SubscriptionPlanDto(plan.Handle!, plan.Name,
            plan.Description, plan.PriceInCents, currency, plan.Interval, plan.IntervalUnit)).ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(CustomerReference(user), cancellationToken);
        if (customer == null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(ToDto).ToArray();
    }

    public async Task<SignupResult> SubscribeAsync(ApplicationUser user, string handle, CancellationToken cancellationToken)
    {
        var site = await _maxio.ReadSiteAsync(cancellationToken);
        var customerReference = CustomerReference(user);
        var signupId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{site.Id}:{user.Id.Length}:{user.Id}:{handle}"))));
        var reference = $"eshop-signup-{signupId}";

        var customer = await _maxio.FindCustomerAsync(customerReference, cancellationToken);
        if (customer != null && await FindSignupAsync(customer.Id, reference, cancellationToken) is { } existing)
        {
            return ConfirmExisting(existing);
        }

        var plans = await _maxio.ListProductsAsync(cancellationToken);
        if (!plans.Any(plan => plan.Handle == handle && CanSubscribe(plan)))
        {
            return new SignupResult(SignupStatus.PlanUnavailable);
        }

        if (customer == null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                return new SignupResult(SignupStatus.EmailRequired);
            }

            customer = await CreateCustomerAsync(user, customerReference, cancellationToken);
        }

        var signup = new SubscriptionSignup { Id = signupId, CreatedAt = DateTimeOffset.UtcNow };
        if (!await ReserveAsync(signup, cancellationToken))
        {
            var confirmed = await FindSignupAsync(customer.Id, reference, cancellationToken);
            return ConfirmExisting(confirmed);
        }

        try
        {
            // Cardless recurring signups collect payment by invoice. Maxio names the method by site architecture.
            var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
            var created = await _maxio.CreateSubscriptionAsync(new NewSubscription(handle, customer.Id, reference, collectionMethod));
            return created.State == "pending" ? new SignupResult(SignupStatus.Pending)
                : new SignupResult(SignupStatus.Created, ToDto(created));
        }
        catch (MaxioException exception) when (exception.Rejected)
        {
            // A definitive validation rejection allows another attempt after the problem is corrected.
            _identityDb.SubscriptionSignups.Remove(signup);
            await _identityDb.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (MaxioException)
        {
            _logger.LogWarning("Subscription signup outcome could not be confirmed for reference {SubscriptionReference}.", reference);
            throw;
        }
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        // Identity profiles only carry a username and email. Maxio requires both name fields.
        var accountName = user.UserName?.Split('@', 2)[0];
        var customer = new NewCustomer(string.IsNullOrWhiteSpace(accountName) ? "eShop" : accountName,
            "Customer", user.Email!, reference);
        try
        {
            return await _maxio.CreateCustomerAsync(customer, cancellationToken);
        }
        catch (MaxioException exception) when (exception.UpstreamStatus == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            // Maxio enforces unique customer references across concurrent calls and retries.
            var existing = await _maxio.FindCustomerAsync(reference, cancellationToken);
            if (existing != null)
            {
                return existing;
            }

            throw;
        }
    }

    private async Task<MaxioSubscription?> FindSignupAsync(long customerId, string reference, CancellationToken cancellationToken)
    {
        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(subscription => subscription.Reference == reference);
    }

    private async Task<bool> ReserveAsync(SubscriptionSignup signup, CancellationToken cancellationToken)
    {
        if (_identityDb.Database.IsInMemory())
        {
            // The developer provider has no SQL unique-constraint exception to catch.
            lock (InMemorySignupLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_identityDb.SubscriptionSignups.Any(item => item.Id == signup.Id))
                {
                    return false;
                }

                _identityDb.SubscriptionSignups.Add(signup);
                _identityDb.SaveChanges();
                return true;
            }
        }

        if (await _identityDb.SubscriptionSignups.AnyAsync(item => item.Id == signup.Id, cancellationToken))
        {
            return false;
        }

        _identityDb.SubscriptionSignups.Add(signup);
        try
        {
            await _identityDb.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            _identityDb.Entry(signup).State = EntityState.Detached;
            return false;
        }
    }

    private static bool CanSubscribe(MaxioProduct plan) => !string.IsNullOrWhiteSpace(plan.Handle)
        && plan.ArchivedAt == null && !plan.RequireCreditCard && !plan.RequireBillingAddress && !plan.RequireShippingAddress;

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{user.Id}";

    private static SignupResult ConfirmExisting(MaxioSubscription? subscription) => subscription is null or { State: "pending" }
        ? new SignupResult(SignupStatus.Pending) : new SignupResult(SignupStatus.Existing, ToDto(subscription));

    private static SubscriptionDto ToDto(MaxioSubscription subscription) => new(subscription.Id,
        subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents, subscription.Currency,
        subscription.Product?.Interval, subscription.Product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
}
