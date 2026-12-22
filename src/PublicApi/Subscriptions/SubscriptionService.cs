using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Maxio-backed subscription service.
///
/// Idempotency strategy for the "never create two customers/subscriptions" requirement:
/// - Customers are keyed by a stable reference ("eshoponweb-{userId}") which Maxio enforces
///   as unique site-wide; a create that loses a race is recovered by looking the customer up again.
/// - Subscriptions are guarded in three layers:
///   (1) subscribes for the same user are serialized in-process (ISubscribeGate), so a
///       double-click cannot pass the "already subscribed?" check twice;
///   (2) an existing live subscription to the plan is returned instead of creating another;
///   (3) the create call carries a deterministic uniqueness_token per (user, plan, minute), so a
///       competing create (e.g. from another instance) is rejected by Maxio with 409; the loser
///       then polls for the in-flight subscription and returns it — never recreating blindly.
///
/// Subscriptions are created with payment_collection_method "remittance" because the seeded
/// plans do not require a payment method; invoices are settled outside the API (sandbox/demo).
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshoponweb-";
    private const string PaymentCollectionMethod = "remittance";
    private static readonly HashSet<string> LiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "trialing",
        "notice",
    };

    private static readonly TimeSpan ConflictPollDelay = TimeSpan.FromSeconds(1);
    private const int ConflictPollAttempts = 6;

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly ISubscribeGate _gate;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        MaxioClient client,
        IOptions<MaxioOptions> options,
        ISubscribeGate gate,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _gate = gate;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new InvalidOperationException(
                "The Maxio product family is not configured: set 'Maxio:ProductFamilyHandle' (environment variable MAXIO_DEFAULT_PRODUCT_FAMILY).");
        }

        var products = await _client.ListFamilyProductsAsync(familyHandle, includeArchived: false, cancellationToken);

        return products
            .Where(p => p.ArchivedAt is null)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscribeResultDto> SubscribeAsync(SubscribeCommand command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command.UserId))
        {
            throw new ArgumentException("A user id is required to subscribe.", nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.ProductHandle))
        {
            throw new ArgumentException("A product handle is required to subscribe.", nameof(command));
        }

        // Serialize subscribes for this user within the process so a double-click cannot slip
        // two concurrent creations past the "already subscribed?" check.
        using var gate = await _gate.AcquireAsync(command.UserId, cancellationToken);

        var customer = await EnsureCustomerAsync(command, cancellationToken);

        var existing = await FindLiveSubscriptionAsync(customer.Id, command.ProductHandle, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation(
                "User {UserId} already has live subscription {SubscriptionId} to {ProductHandle}; returning it.",
                command.UserId, existing.Id, command.ProductHandle);
            return new SubscribeResultDto(MapSubscription(existing), AlreadySubscribed: true, customer.Id);
        }

        // Cross-instance backstop: the token is deterministic per (user, plan, minute), so a
        // second create arriving in the same minute — e.g. from another server instance — is
        // rejected by Maxio with 409 instead of duplicating the subscription. The minute bucket
        // keeps a later, legitimate retry (after a failed attempt consumed the token) unblocked.
        var uniquenessToken = DeterministicToken(
            $"eshop-subscribe|{command.UserId}|{command.ProductHandle}|{DateTime.UtcNow:yyyyMMddHHmm}");

        try
        {
            var created = await _client.CreateSubscriptionAsync(
                customer.Id, command.ProductHandle, PaymentCollectionMethod, uniquenessToken, cancellationToken);
            return new SubscribeResultDto(MapSubscription(created), AlreadySubscribed: false, customer.Id);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateSubmission)
        {
            // The first request was delivered but its outcome is unknown. Poll for the competing
            // creation to become visible instead of recreating blindly (which would duplicate it).
            _logger.LogInformation(
                "Duplicate submission for user {UserId} plan {ProductHandle}; polling for the in-flight subscription.",
                command.UserId, command.ProductHandle);

            for (var attempt = 1; attempt <= ConflictPollAttempts; attempt++)
            {
                await Task.Delay(ConflictPollDelay, cancellationToken);

                var raced = await FindLiveSubscriptionAsync(customer.Id, command.ProductHandle, cancellationToken);
                if (raced is not null)
                {
                    return new SubscribeResultDto(MapSubscription(raced), AlreadySubscribed: true, customer.Id);
                }
            }

            // Still nothing after polling: the competing creation did not land (or is still
            // processing). Surface a retryable conflict rather than risk a duplicate.
            throw new MaxioApiException(
                System.Net.HttpStatusCode.Conflict,
                "/subscriptions.json",
                new[]
                {
                    $"A subscription creation for plan '{command.ProductHandle}' is already in progress. " +
                    "Please retry in a few seconds.",
                },
                rawBody: null);
        }
    }

    public async Task<IReadOnlyList<MySubscriptionDto>> GetMySubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerByReferenceAsync(CustomerReferencePrefix + userId, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MySubscriptionDto>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(MapSubscription).ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscribeCommand command, CancellationToken cancellationToken)
    {
        var reference = CustomerReferencePrefix + command.UserId;

        var customer = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var (firstName, lastName) = SplitName(command.UserName, command.Email);
        try
        {
            return await _client.CreateCustomerAsync(
                reference, command.Email, firstName, lastName, Guid.NewGuid().ToString(), cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict ||
                                           ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            // Lost a race creating the customer (Maxio enforces reference uniqueness) — read it back.
            customer = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    private async Task<MaxioSubscription?> FindLiveSubscriptionAsync(
        long customerId,
        string productHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s =>
            s.State is not null &&
            LiveStates.Contains(s.State) &&
            string.Equals(s.Product?.Handle, productHandle, StringComparison.OrdinalIgnoreCase));
    }

    private static string DeterministicToken(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return new Guid(hash[..16]).ToString();
    }

    private static (string FirstName, string LastName) SplitName(string? userName, string? email)
    {
        var source = !string.IsNullOrWhiteSpace(userName) ? userName : email;
        if (string.IsNullOrWhiteSpace(source))
        {
            return ("eShop", "Customer");
        }

        var local = source.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return ("eShop", "Customer");
        }

        var firstName = Capitalize(parts[0]);
        var lastName = parts.Length > 1 ? Capitalize(string.Join(" ", parts.Skip(1))) : "Customer";
        return (firstName, lastName);
    }

    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value[1..];

    private static SubscriptionPlanDto MapPlan(MaxioProduct product) => new(
        product.Id,
        product.Handle ?? string.Empty,
        product.Name ?? string.Empty,
        product.Description,
        product.PriceInCents ?? 0,
        product.Interval ?? 1,
        product.IntervalUnit ?? "month",
        product.InitialChargeInCents,
        product.TrialPriceInCents,
        product.TrialInterval,
        product.TrialIntervalUnit,
        product.RequireCreditCard);

    private static MySubscriptionDto MapSubscription(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.State ?? string.Empty,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit,
        subscription.CurrentPeriodStartedAt,
        subscription.CurrentPeriodEndsAt,
        subscription.NextAssessmentAt,
        subscription.CreatedAt,
        subscription.ActivatedAt,
        subscription.CanceledAt,
        subscription.PaymentCollectionMethod);
}