using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionBilling
{
    public const string AuthorizationPolicy = "SubscriptionBilling";

    // Serialize duplicate requests within this host. The SQL key also protects across hosts.
    private static readonly SemaphoreSlim[] SignupLocks = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();

    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _identityDb;
    private readonly ILogger<SubscriptionBilling> _logger;
    private readonly string _familyHandle;

    public SubscriptionBilling(MaxioClient maxio, AppIdentityDbContext identityDb, IOptions<MaxioOptions> options,
        ILogger<SubscriptionBilling> logger)
    {
        _maxio = maxio;
        _identityDb = identityDb;
        _logger = logger;
        _familyHandle = options.Value.ProductFamilyHandle!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await _maxio.GetSiteAsync(cancellationToken);
        var products = await _maxio.ListProductsAsync(_familyHandle, cancellationToken);
        return products.Where(IsAvailable)
            .Select(product => new SubscriptionPlan(product.Handle!, product.Name, product.Description,
                product.PriceInCents, site.Currency, product.Interval, product.IntervalUnit))
            .ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(
        ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerAsync(CustomerReference(user), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _maxio.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(subscription => ToDetails(subscription)).ToArray();
    }

    public async Task<(SubscriptionDetails Details, bool Created)> SubscribeAsync(
        ApplicationUser user, string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user);
        var identity = $"{customerReference}\0{_familyHandle}\0{planHandle}";
        var reference = $"eshoponweb-subscription-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))}";
        var signupLock = SignupLocks[StringComparer.Ordinal.GetHashCode(reference) & (SignupLocks.Length - 1)];
        await signupLock.WaitAsync(cancellationToken);
        try
        {
            var site = await _maxio.GetSiteAsync(cancellationToken);
            var existing = await _maxio.FindSubscriptionAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return (OwnedDetails(existing, customerReference, reference, site.Currency), false);
            }

            if (await _identityDb.SubscriptionSignups.FindAsync(
                new object[] { site.Id, reference }, cancellationToken) is not null)
            {
                throw SignupPending();
            }

            var product = await _maxio.FindProductAsync(planHandle, cancellationToken);
            if (product is null || product.Handle != planHandle || !IsAvailable(product))
            {
                throw new BillingException(StatusCodes.Status404NotFound, "The subscription plan is unavailable.");
            }

            var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var signup = await ReserveSignupAsync(site.Id, reference);
            try
            {
                var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
                var subscription = await _maxio.CreateSubscriptionAsync(
                    new MaxioCreateSubscription(planHandle, customer.Id, reference, paymentCollectionMethod));
                if (subscription.Product?.Handle != planHandle || subscription.ProductPriceInCents is null)
                {
                    throw BillingException.InvalidMaxioResponse();
                }

                return (OwnedDetails(subscription, customerReference, reference, site.Currency), true);
            }
            catch (BillingException exception) when (exception.StatusCode == StatusCodes.Status422UnprocessableEntity)
            {
                // Release the reservation only after an explicit rejection and a successful lookup.
                existing = await _maxio.FindSubscriptionAsync(reference, CancellationToken.None);
                if (existing is not null)
                {
                    return (OwnedDetails(existing, customerReference, reference, site.Currency), false);
                }

                _identityDb.SubscriptionSignups.Remove(signup);
                await _identityDb.SaveChangesAsync(CancellationToken.None);
                throw new BillingException(StatusCodes.Status422UnprocessableEntity,
                    "Maxio rejected enrollment for this plan.");
            }
            catch (BillingException)
            {
                _logger.LogWarning(
                    "Could not confirm Maxio signup {Reference} on site {SiteId}. The reservation was retained.",
                    reference, site.Id);
                throw;
            }
        }
        finally
        {
            signupLock.Release();
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new BillingException(StatusCodes.Status422UnprocessableEntity,
                "Add an email address to your account before subscribing.");
        }

        try
        {
            // eShop's Identity user only supplies an email. Maxio requires two name fields.
            return await _maxio.CreateCustomerAsync(
                new MaxioCreateCustomer("eShop", "Shopper", user.Email, reference), cancellationToken);
        }
        catch (BillingException exception) when (exception.StatusCode == StatusCodes.Status422UnprocessableEntity)
        {
            // Maxio enforces unique customer references, including signups to different plans.
            return await _maxio.FindCustomerAsync(reference, cancellationToken)
                ?? throw new BillingException(StatusCodes.Status422UnprocessableEntity,
                    "Maxio rejected the account details for billing.");
        }
    }

    private async Task<SubscriptionSignup> ReserveSignupAsync(long siteId, string reference)
    {
        var signup = new SubscriptionSignup { SiteId = siteId, Reference = reference, ReservedAt = DateTimeOffset.UtcNow };
        _identityDb.SubscriptionSignups.Add(signup);
        try
        {
            await _identityDb.SaveChangesAsync(CancellationToken.None);
            return signup;
        }
        catch (DbUpdateException)
        {
            _identityDb.Entry(signup).State = EntityState.Detached;
            if (await _identityDb.SubscriptionSignups.AnyAsync(
                existing => existing.SiteId == siteId && existing.Reference == reference))
            {
                throw SignupPending();
            }

            throw;
        }
    }

    private bool IsAvailable(MaxioProduct product) =>
        product.ProductFamily?.Handle == _familyHandle && !string.IsNullOrWhiteSpace(product.Handle) &&
        product.ArchivedAt is null && !product.RequireCreditCard &&
        !product.RequireBillingAddress && !product.RequireShippingAddress;

    private static string CustomerReference(ApplicationUser user) => $"eshoponweb-customer-{user.Id}";

    private static BillingException SignupPending() =>
        new(StatusCodes.Status409Conflict, "An enrollment for this plan is being confirmed. Check My Subscriptions or retry shortly.");

    private static SubscriptionDetails OwnedDetails(
        MaxioSubscription subscription, string customerReference, string reference, string currency)
    {
        if (subscription.Reference != reference || subscription.Customer?.Reference != customerReference)
        {
            throw BillingException.InvalidMaxioResponse();
        }

        return ToDetails(subscription, currency);
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription, string? defaultCurrency = null) =>
        new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
            subscription.Currency ?? defaultCurrency, subscription.Product?.Interval, subscription.Product?.IntervalUnit,
            subscription.State, subscription.NextAssessmentAt);
}
