using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maxio-backed <see cref="ISubscriptionService"/>. Maxio Advanced Billing is the billing
/// system of record: the customer/subscription mapping lives in Maxio (keyed off a stable
/// reference derived from the authenticated user), so it survives application restarts even
/// when the eShopOnWeb database is the ephemeral in-memory provider.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>Prefix used to namespace Maxio references owned by eShopOnWeb.</summary>
    private const string ReferencePrefix = "eshopweb";

    /// <summary>Maxio payment collection method that bills by invoice (no card required).</summary>
    private const string RemittanceCollection = "remittance";

    private readonly IMaxioBillingClient _client;
    private readonly ICurrentUser _currentUser;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioBillingClient client,
        ICurrentUser currentUser,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _currentUser = currentUser;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<ListSubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = ResolveProductFamilyLocator();

        var products = await _client.ListProductsAsync(family, cancellationToken);
        var components = await _client.ListComponentsAsync(family, cancellationToken);

        var response = new ListSubscriptionPlansResponse(Guid.NewGuid());

        foreach (var product in products.Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle)))
        {
            response.SubscriptionPlans.Add(MapProductToPlanDto(product));
        }

        foreach (var component in components.Where(c => !c.Archived && !string.IsNullOrWhiteSpace(c.Handle)))
        {
            response.Components.Add(new SubscriptionComponentDto
            {
                Handle = component.Handle!,
                Name = component.Name ?? component.Handle!,
                Description = component.Description,
                Kind = component.Kind,
                PricingScheme = component.PricingScheme,
                UnitName = component.UnitName,
                UnitPrice = component.UnitPrice
            });
        }

        return response;
    }

    public async Task<SubscriptionDto> SubscribeAsync(SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var user = RequireUser();
        var customer = await EnsureCustomerAsync(user, cancellationToken);
        var product = await ResolveProductAsync(request.ProductHandle, cancellationToken);

        var (subscription, created) = await SubscribeCoreAsync(customer, product, cancellationToken);

        var dto = MapSubscriptionToDto(subscription);
        dto.Created = created;
        return dto;
    }

    public async Task<MySubscriptionsResponse> GetMySubscriptionsAsync(CancellationToken cancellationToken = default)
    {
        var user = RequireUser();
        var response = new MySubscriptionsResponse(Guid.NewGuid());

        var reference = BuildCustomerReference(user);
        var customer = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is null)
        {
            // The user has never subscribed — no Maxio customer exists yet.
            return response;
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        foreach (var subscription in subscriptions.OrderByDescending(s => s.CreatedAt))
        {
            response.Subscriptions.Add(MapSubscriptionToDto(subscription));
        }

        return response;
    }

    #region Subscribe core (idempotency)

    private async Task<(MaxioSubscription Subscription, bool Created)> SubscribeCoreAsync(
        MaxioCustomer customer, MaxioProduct product, CancellationToken cancellationToken)
    {
        var customerReference = customer.Reference ?? throw new InvalidOperationException("Maxio customer is missing a reference.");
        var baseReference = BuildSubscriptionReference(customerReference, product.Handle!);

        // Idempotency: look for an existing subscription keyed off the deterministic reference.
        var existing = await _client.FindSubscriptionByReferenceAsync(baseReference, cancellationToken);

        var referenceToUse = baseReference;
        if (existing is not null)
        {
            if (IsLiveState(existing.State))
            {
                _logger.LogInformation(
                    "User {User} already has subscription {SubscriptionId} ({State}) for plan {Plan}; returning existing.",
                    customerReference, existing.Id, existing.State, product.Handle);
                return (existing, false);
            }

            // The prior subscription reached an end-of-life state (canceled/expired). Re-enroll
            // with a fresh unique reference so Maxio's reference-uniqueness constraint is respected.
            referenceToUse = $"{baseReference}--{Guid.NewGuid():N}";
            _logger.LogInformation(
                "User {User} has a terminal subscription {SubscriptionId} ({State}) for plan {Plan}; re-enrolling.",
                customerReference, existing.Id, existing.State, product.Handle);
        }

        try
        {
            var created = await CreateSubscriptionWithPaymentFallbackAsync(customer, product.Handle!, referenceToUse, product.RequireCreditCard, cancellationToken);
            return (created, true);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateReference)
        {
            // A concurrent/duplicate request won the race and created the subscription.
            var found = await _client.FindSubscriptionByReferenceAsync(referenceToUse, cancellationToken)
                        ?? await _client.FindSubscriptionByReferenceAsync(baseReference, cancellationToken);
            if (found is not null)
            {
                _logger.LogInformation(
                    "Concurrent subscribe for {User}/{Plan} detected; returning existing subscription {SubscriptionId}.",
                    customerReference, product.Handle, found.Id);
                return (found, false);
            }

            throw;
        }
    }

    private async Task<MaxioSubscription> CreateSubscriptionWithPaymentFallbackAsync(
        MaxioCustomer customer, string productHandle, string reference, bool requireCreditCard, CancellationToken cancellationToken)
    {
        var payload = new MaxioSubscriptionCreate
        {
            ProductHandle = productHandle,
            CustomerId = customer.Id,
            Reference = reference,
            UniquenessToken = Guid.NewGuid().ToString()
        };

        try
        {
            return await _client.CreateSubscriptionAsync(payload, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.IsNoPaymentMethodOnFile && !requireCreditCard)
        {
            // The plan does not require a card on file, but the site's default (automatic)
            // collection cannot charge without one. Re-enroll using remittance (invoice)
            // collection so the subscription can be created without capturing a card.
            // (Plans that genuinely require a card are not retried this way — the "no payment
            // method" error is surfaced to the caller instead.)
            _logger.LogInformation(
                "Maxio reported no payment method on file for plan {Plan}; retrying with {Method} collection.",
                productHandle, RemittanceCollection);

            payload.PaymentCollectionMethod = RemittanceCollection;
            payload.UniquenessToken = Guid.NewGuid().ToString();
            return await _client.CreateSubscriptionAsync(payload, cancellationToken);
        }
    }

    #endregion

    #region Customer & product resolution

    private async Task<MaxioCustomer> EnsureCustomerAsync(ICurrentUser user, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(user);

        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName, email) = DeriveCustomerNameAndEmail(user);
        var create = new MaxioCustomerCreate
        {
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            Reference = reference
        };

        try
        {
            var created = await _client.CreateCustomerAsync(create, cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} for {User}.", created.Id, reference);
            return created;
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateReference)
        {
            // A concurrent request created the customer first; use it.
            var found = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (found is not null)
            {
                return found;
            }

            throw;
        }
    }

    private async Task<MaxioProduct> ResolveProductAsync(string? productHandle, CancellationToken cancellationToken)
    {
        var family = ResolveProductFamilyLocator();
        var products = await _client.ListProductsAsync(family, cancellationToken);

        var available = products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .ToList();

        if (available.Count == 0)
        {
            throw new InvalidOperationException(
                $"No subscription plans are available in the configured Maxio product family '{_options.ProductFamilyHandle}'.");
        }

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            // No explicit plan requested — default to the first available plan.
            return available[0];
        }

        var match = available.FirstOrDefault(p =>
            string.Equals(p.Handle, productHandle, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            throw new SubscriptionPlanNotFoundException(productHandle);
        }

        return match;
    }

    private string ResolveProductFamilyLocator()
    {
        var configured = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(configured))
        {
            throw new InvalidOperationException(
                $"Maxio is not configured: '{MaxioOptions.SectionName}:ProductFamilyHandle' is missing.");
        }

        configured = configured.Trim();

        // Accept either a numeric product-family id or a handle (prefixed with "handle:").
        return long.TryParse(configured, out _) ? configured : $"handle:{configured}";
    }

    #endregion

    #region Identity & reference helpers

    private ICurrentUser RequireUser()
    {
        if (!_currentUser.IsAuthenticated || string.IsNullOrWhiteSpace(_currentUser.UserName))
        {
            throw new UnauthenticatedException();
        }

        return _currentUser;
    }

    /// <summary>
    /// Builds the stable Maxio customer reference for a user. Uses the user name (e-mail in
    /// eShopOnWeb), which is stable across restarts, rather than the database id (which the
    /// in-memory provider regenerates on every run).
    /// </summary>
    private static string BuildCustomerReference(ICurrentUser user) =>
        $"{ReferencePrefix}:{user.UserName}";

    private static string BuildSubscriptionReference(string customerReference, string productHandle) =>
        $"{customerReference}::{productHandle}";

    private static (string FirstName, string LastName, string Email) DeriveCustomerNameAndEmail(ICurrentUser user)
    {
        var userName = user.UserName ?? "customer";
        var email = userName.Contains('@') ? userName : $"{userName}@eshoponweb.local";

        var localPart = userName.Contains('@') ? userName.Split('@')[0] : userName;
        var normalized = new string(localPart.Where(char.IsLetterOrDigit).ToArray());

        var firstName = normalized.Length > 0
            ? char.ToUpperInvariant(normalized[0]) + normalized.Substring(1)
            : "eShop";

        return (firstName, "Subscriber", email);
    }

    /// <summary>
    /// Maxio subscription states that represent an ongoing (non-terminal) subscription.
    /// Everything else (canceled, expired, failed_to_create, trial_ended, ...) is terminal.
    /// </summary>
    private static bool IsLiveState(string? state) =>
        state?.ToLowerInvariant() switch
        {
            "active" or "trialing" or "pending" or "assessing" or "paused" or "past_due"
                or "unpaid" or "on_hold" or "suspended" or "awaiting_signup" or "soft_failure" => true,
            _ => false
        };

    #endregion

    #region Mapping

    private static SubscriptionPlanDto MapProductToPlanDto(MaxioProduct product) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = FormatPrice(product.PriceInCents),
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        IntervalDisplay = FormatInterval(product.Interval, product.IntervalUnit),
        TrialPriceInCents = product.TrialPriceInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        InitialChargeInCents = product.InitialChargeInCents,
        Taxable = product.Taxable,
        RequireCreditCard = product.RequireCreditCard
    };

    private static SubscriptionDto MapSubscriptionToDto(MaxioSubscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : subscription.Product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name ?? subscription.Product?.Handle,
            PriceInCents = priceInCents,
            Price = FormatPrice(priceInCents),
            IntervalUnit = subscription.Product?.IntervalUnit,
            BalanceInCents = subscription.BalanceInCents,
            Balance = FormatPrice(subscription.BalanceInCents),
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            ExpiresAt = subscription.ExpiresAt,
            CanceledAt = subscription.CanceledAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            Created = false
        };
    }

    private static string FormatPrice(long cents) =>
        (cents / 100m).ToString("$##0.00", CultureInfo.InvariantCulture);

    private static string FormatInterval(int interval, string? unit)
    {
        if (string.IsNullOrWhiteSpace(unit))
        {
            return string.Empty;
        }

        var unitText = interval == 1 ? unit : $"{interval} {unit}s";
        return $"per {unitText}";
    }

    #endregion
}