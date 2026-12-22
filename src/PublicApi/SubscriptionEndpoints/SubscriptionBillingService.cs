using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Orchestrates the Maxio-backed subscription billing flow:
/// resolves the eShopOnWeb identity, ensures a Maxio customer, and creates or
/// reuses subscriptions. All Maxio state lives in Maxio (the billing system of
/// record); this service adds no persistence of its own.
/// </summary>
public class SubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>
    /// Subscription states that are no longer "live" for idempotency purposes.
    /// Any other state (active, trialing, past_due, collections_hold, ...) counts
    /// as an existing subscription and blocks creating a duplicate.
    /// </summary>
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "delinquent"
    };

    private readonly IMaxioClient _maxioClient;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IMaxioClient maxioClient,
        UserManager<ApplicationUser> userManager,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionBillingService> logger)
    {
        _maxioClient = maxioClient;
        _userManager = userManager;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _maxioClient.ListProductsAsync(GetProductFamilyHandle(), cancellationToken);
        var currency = await _maxioClient.GetSiteCurrencyAsync(cancellationToken);

        return products
            .Where(p => p.ArchivedAt == null)
            .OrderBy(p => p.PriceInCents ?? 0)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SubscriptionPlanDto
            {
                Id = p.Id,
                Handle = p.Handle,
                Name = p.Name,
                Description = p.Description,
                Price = (p.PriceInCents ?? 0) / 100m,
                Interval = p.Interval ?? 0,
                IntervalUnit = p.IntervalUnit,
                Currency = currency
            })
            .ToList();
    }

    public async Task<SubscriptionOutcome> SubscribeAsync(string userName, string? planHandle, long? planId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle) && planId == null)
        {
            throw new ArgumentException("Either planHandle or planId must be provided.", nameof(planHandle));
        }

        var user = await _userManager.FindByNameAsync(userName)
                   ?? throw new UserNotFoundException(userName);

        var customer = await EnsureCustomerAsync(user, cancellationToken);

        var product = await FindPlanAsync(planHandle, planId, cancellationToken);

        // Idempotency: never create a second live subscription to the same plan.
        var existingSubscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = existingSubscriptions.FirstOrDefault(s =>
            s.Product?.Id == product.Id &&
            !TerminalStates.Contains(s.State ?? string.Empty));

        if (existing != null)
        {
            _logger.LogInformation(
                "User {UserName} already has live subscription {SubscriptionId} to plan {PlanHandle}; reusing it.",
                userName, existing.Id, product.Handle);

            var currency = await _maxioClient.GetSiteCurrencyAsync(cancellationToken);
            return new SubscriptionOutcome(MapSubscription(existing, currency), AlreadySubscribed: true);
        }

        var created = await _maxioClient.CreateSubscriptionAsync(new NewMaxioSubscription
        {
            CustomerId = customer.Id,
            // Identify the product by handle when available (stable across re-seeds), else by id.
            ProductHandle = string.IsNullOrWhiteSpace(product.Handle) ? null : product.Handle,
            ProductId = string.IsNullOrWhiteSpace(product.Handle) ? product.Id : null,
            // "remittance" bills the subscription by invoice and is the Maxio-supported way to
            // subscribe without capturing a payment method at signup. With the site default
            // ("automatic"), Maxio rejects signup with a positive balance and no payment method
            // on file (422: "No payment method was on file for the $X balance") — verified against
            // the Maxio sandbox. The seeded plans require no credit card, so remittance lets the
            // hero flow work without card capture / 3-DS while Maxio remains the billing system
            // of record (invoices and next-assessment dates are managed there).
            PaymentCollectionMethod = "remittance"
        }, cancellationToken);

        _logger.LogInformation(
            "Created Maxio subscription {SubscriptionId} (state {State}) for user {UserName} on plan {PlanHandle}.",
            created.Id, created.State, userName, product.Handle);

        var createCurrency = await _maxioClient.GetSiteCurrencyAsync(cancellationToken);
        return new SubscriptionOutcome(MapSubscription(created, createCurrency), AlreadySubscribed: false);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var user = await _userManager.FindByNameAsync(userName)
                   ?? throw new UserNotFoundException(userName);

        var reference = GetCustomerReference(user);
        var customer = await _maxioClient.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer == null)
        {
            // The user has never subscribed — not an error.
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var currency = await _maxioClient.GetSiteCurrencyAsync(cancellationToken);

        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(s => MapSubscription(s, currency))
            .ToList();
    }

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user, keyed on the user's
    /// identity id as the Maxio customer reference. Maxio enforces reference uniqueness,
    /// so a double-click (or a concurrent request) can never create two customers:
    /// the loser of the race re-reads the winner's customer.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = GetCustomerReference(user);

        var existing = await _maxioClient.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        var (firstName, lastName) = SplitUserName(user.UserName ?? user.Email ?? "eshop user");

        try
        {
            return await _maxioClient.CreateCustomerAsync(new NewMaxioCustomer
            {
                FirstName = firstName,
                LastName = lastName,
                Email = user.Email ?? user.UserName,
                Reference = reference
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            // Possible race: another request created the customer concurrently.
            var raced = await _maxioClient.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced != null)
            {
                _logger.LogInformation("Maxio customer for reference {Reference} was created concurrently; reusing it.", reference);
                return raced;
            }

            throw;
        }
    }

    private async Task<MaxioProduct> FindPlanAsync(string? planHandle, long? planId, CancellationToken cancellationToken)
    {
        var products = await _maxioClient.ListProductsAsync(GetProductFamilyHandle(), cancellationToken);
        var product = products.FirstOrDefault(p => p.ArchivedAt == null &&
            (planId != null
                ? p.Id == planId.Value
                : string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase)));

        if (product == null)
        {
            throw new SubscriptionPlanNotFoundException(
                $"No subscription plan found in product family '{_options.ProductFamilyHandle}'" +
                (planId != null ? $" with id {planId}." : $" with handle '{planHandle}'."));
        }

        return product;
    }

    private string GetProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured; cannot resolve subscription plans.");
        }

        return _options.ProductFamilyHandle!;
    }

    /// <summary>
    /// The Maxio customer reference for an eShopOnWeb user. The identity id is stable for
    /// the life of the user account, which makes customer creation idempotent.
    /// </summary>
    private static string GetCustomerReference(ApplicationUser user) => user.Id;

    private static (string FirstName, string LastName) SplitUserName(string userName)
    {
        var parts = userName.Split('@', 2);
        return parts.Length == 2
            ? (parts[0], parts[1])
            : (userName, userName);
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription s, string? currency) => new()
    {
        Id = s.Id,
        State = s.State,
        ProductName = s.Product?.Name,
        ProductHandle = s.Product?.Handle,
        Price = (s.Product?.PriceInCents ?? 0) / 100m,
        Interval = s.Product?.Interval ?? 0,
        IntervalUnit = s.Product?.IntervalUnit,
        Currency = currency,
        Balance = (s.BalanceInCents ?? 0) / 100m,
        CurrentPeriodStartedAt = s.CurrentPeriodStartedAt,
        CurrentPeriodEndedAt = s.CurrentPeriodEndedAt,
        // Maxio models the next billing/assessment date as next_assessment_at,
        // falling back to the end of the current period.
        NextBillingAt = s.NextAssessmentAt ?? s.CurrentPeriodEndedAt,
        CreatedAt = s.CreatedAt,
        ActivatedAt = s.ActivatedAt,
        CanceledAt = s.CanceledAt
    };
}