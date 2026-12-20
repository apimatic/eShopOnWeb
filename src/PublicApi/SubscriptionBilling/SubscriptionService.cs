using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Orchestrates the subscribe flow against Maxio. Maxio is the system of record: the
/// eShopOnWeb user is mapped to a Maxio customer by a deterministic <c>reference</c>, so no
/// local user-to-subscription table is needed (and nothing is lost when the demo in-memory
/// database restarts).
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshopweb:";

    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    private readonly MaxioApiClient _client;
    private readonly SubscriptionCoordinator _coordinator;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioApiClient client,
        SubscriptionCoordinator coordinator,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _coordinator = coordinator;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _client.ListProductsAsync(cancellationToken);

        return products
            .Where(p => string.IsNullOrWhiteSpace(p.ArchivedAt) && !string.IsNullOrWhiteSpace(p.Handle))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle!,
                Name = p.Name,
                Description = p.Description,
                Price = ToMajorUnits(p.PriceInCents),
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit,
                InitialCharge = ToMajorUnits(p.InitialChargeInCents ?? 0),
                RequiresPaymentMethod = p.RequireCreditCard
            })
            .ToList();
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        string userReference,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userReference)) throw new ArgumentException("A user reference is required.", nameof(userReference));
        if (string.IsNullOrWhiteSpace(planHandle)) throw new ArgumentException("A plan handle is required.", nameof(planHandle));

        var customerReference = BuildCustomerReference(userReference);
        var gate = _coordinator.GetGate(customerReference);
        await gate.WaitAsync(cancellationToken);

        try
        {
            var customer = await FindOrCreateCustomerAsync(customerReference, userReference, cancellationToken);

            // Idempotency: never create a second live subscription for the same user + plan.
            var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            var existing = subscriptions.FirstOrDefault(s => IsLiveMatch(s, planHandle));
            if (existing is not null)
            {
                _logger.LogInformation("Returning existing Maxio subscription {SubscriptionId} for {CustomerReference}.",
                    existing.Id, customerReference);
                return Map(existing, alreadySubscribed: true);
            }

            try
            {
                var created = await _client.CreateSubscriptionAsync(
                    customer.Id,
                    planHandle,
                    BuildSubscriptionReference(customerReference, planHandle),
                    cancellationToken);
                return Map(created, alreadySubscribed: false);
            }
            catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            {
                // A concurrent instance may have created it between our read and write.
                var raced = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
                var match = raced.FirstOrDefault(s => IsLiveMatch(s, planHandle));
                if (match is not null) return Map(match, alreadySubscribed: true);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(
        string userReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userReference)) throw new ArgumentException("A user reference is required.", nameof(userReference));

        var customer = await _client.LookupCustomerByReferenceAsync(BuildCustomerReference(userReference), cancellationToken);
        if (customer is null) return Array.Empty<SubscriptionDto>();

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Where(s => !string.Equals(s.State, "failed_to_create", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => ParseDate(s.CreatedAt) ?? DateTimeOffset.MinValue)
            .Select(s => Map(s, alreadySubscribed: false))
            .ToList();
    }

    private async Task<MaxioCustomer> FindOrCreateCustomerAsync(
        string customerReference,
        string userReference,
        CancellationToken cancellationToken)
    {
        var customer = await _client.LookupCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is not null) return customer;

        var (email, firstName) = DeriveIdentity(userReference);
        try
        {
            return await _client.CreateCustomerAsync(customerReference, email, firstName, "Subscriber", cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            var raced = await _client.LookupCustomerByReferenceAsync(customerReference, cancellationToken);
            if (raced is not null) return raced;
            throw;
        }
    }

    private static bool IsLiveMatch(MaxioSubscription subscription, string planHandle) =>
        !TerminalStates.Contains(subscription.State) &&
        string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase);

    private static string BuildCustomerReference(string userReference) =>
        CustomerReferencePrefix + userReference.Trim().ToLowerInvariant();

    private static string BuildSubscriptionReference(string customerReference, string planHandle) =>
        $"{customerReference}:{planHandle.Trim().ToLowerInvariant()}";

    private static (string Email, string FirstName) DeriveIdentity(string userReference)
    {
        var trimmed = userReference.Trim();
        var at = trimmed.IndexOf('@');
        var trailingAt = trimmed.LastIndexOf('@');
        var isEmail = at > 0 && at == trailingAt && trimmed.IndexOf('.', at + 1) > 0;

        if (!isEmail)
        {
            var local = new string(trimmed.Where(char.IsLetterOrDigit).ToArray());
            if (local.Length == 0) local = "subscriber";
            return ($"{local}@users.noreply.eshop.local", local);
        }

        var namePart = trimmed[..at];
        var firstName = new string(namePart.Where(char.IsLetterOrDigit).ToArray());
        return (trimmed, string.IsNullOrEmpty(firstName) ? "Subscriber" : firstName);
    }

    private static decimal ToMajorUnits(int cents) => cents / 100m;

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private static SubscriptionDto Map(MaxioSubscription subscription, bool alreadySubscribed) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference ?? string.Empty,
        State = subscription.State,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name ?? string.Empty,
        Price = ToMajorUnits(subscription.ProductPriceInCents),
        Interval = subscription.Product?.Interval ?? 0,
        IntervalUnit = subscription.Product?.IntervalUnit ?? string.Empty,
        NextBillingDate = ParseDate(subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt),
        CreatedAt = ParseDate(subscription.CreatedAt),
        CustomerId = subscription.Customer?.Id ?? 0,
        AlreadySubscribed = alreadySubscribed
    };
}
