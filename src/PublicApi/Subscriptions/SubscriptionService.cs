using System.Net;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Orchestrates the subscribe flow against Maxio Advanced Billing.
///
/// Maxio is the system of record for the user-to-subscription mapping:
///   customer.reference   = "eshop:{email}"
///   subscription.reference = "eshop:{email}:subscription:{planHandle}"
/// Both references are deterministic, so no local database table is required.
/// Every POST also carries a fresh uniqueness_token (Maxio duplicate-prevention docs).
/// </summary>
internal sealed class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop:";
    private const string SubscriptionReferencePart = ":subscription:";

    private readonly IMaxioClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient client,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var familyPath = $"product_families/handle:{Encode(_settings.ProductFamilyHandle)}.json";
        var family = await _client.GetAsync<MaxioProductFamilyResponse>(familyPath, cancellationToken);
        if (family?.ProductFamily is null || family.ProductFamily.ArchivedAt is not null)
        {
            throw new MaxioConfigurationException(
                $"The configured Maxio product family '{_settings.ProductFamilyHandle}' was not found or is archived.");
        }

        var productsPath = $"product_families/handle:{Encode(_settings.ProductFamilyHandle)}/products.json?per_page=200";
        var products = await _client.GetAsync<List<MaxioProductResponse>>(productsPath, cancellationToken)
                       ?? new List<MaxioProductResponse>();

        var plans = new List<SubscriptionPlanDto>();
        foreach (var product in products.Where(p => p.Product is not null)
                                        .Select(p => p.Product!)
                                        .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                                        .OrderBy(p => p.Handle, StringComparer.Ordinal))
        {
            var pricePoint = await GetDefaultPricePointAsync(product.Id, cancellationToken);
            plans.Add(MapPlan(product, pricePoint));
        }

        return plans;
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string? planHandle, CancellationToken cancellationToken)
    {
        var normalizedUser = NormalizeUserName(userName);
        var requestedHandle = string.IsNullOrWhiteSpace(planHandle) ? null : planHandle.Trim();

        // Return the existing subscription before touching the catalog or customer: a repeat click
        // must never create a second customer or subscription, even if the plan was later archived.
        if (requestedHandle is not null)
        {
            var prior = await FindSubscriptionAsync(SubscriptionReference(normalizedUser, requestedHandle), cancellationToken);
            if (prior is not null)
            {
                return new SubscribeResult(MapSubscription(prior), true);
            }
        }

        var plan = await ResolvePlanAsync(requestedHandle, cancellationToken);
        var handle = plan.Handle;
        var subscriptionReference = SubscriptionReference(normalizedUser, handle);

        var existing = await FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return new SubscribeResult(MapSubscription(existing), true);
        }

        var customer = await EnsureCustomerAsync(normalizedUser, CustomerReference(normalizedUser), cancellationToken);
        var (created, wasCreated) = await CreateSubscriptionAsync(
            customer.Id, handle, subscriptionReference, cancellationToken);

        _logger.LogInformation(
            "Subscribed Maxio customer {CustomerId} to plan {PlanHandle} (subscription {SubscriptionId}).",
            customer.Id, handle, created.Id);

        return new SubscribeResult(MapSubscription(created), !wasCreated);
    }

    public async Task<MySubscriptionsResult> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        var normalizedUser = NormalizeUserName(userName);
        var customerReference = CustomerReference(normalizedUser);
        var customer = await FindCustomerAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return new MySubscriptionsResult(null, Array.Empty<SubscriptionDto>());
        }

        var response = await _client.GetAsync<List<MaxioSubscriptionResponse>>(
            $"customers/{customer.Id}/subscriptions.json", cancellationToken);

        var subscriptions = (response ?? new List<MaxioSubscriptionResponse>())
            .Where(item => item.Subscription is not null)
            .Select(item => item.Subscription!)
            .Where(subscription => BelongsToThisApp(subscription, customerReference))
            .Select(MapSubscription)
            .OrderByDescending(subscription => subscription.CreatedAtUtc)
            .ToList();

        return new MySubscriptionsResult(
            new MaxioCustomerSummary
            {
                Id = customer.Id,
                Reference = customer.Reference,
                Email = customer.Email
            },
            subscriptions);
    }

    private bool BelongsToThisApp(MaxioSubscription subscription, string customerReference)
    {
        var prefix = customerReference + SubscriptionReferencePart;
        if (subscription.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true)
        {
            return true;
        }

        // Fall back to the configured family for subscriptions created without our reference scheme.
        return string.Equals(subscription.Product?.ProductFamily?.Handle,
            _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<SubscriptionPlanDto> ResolvePlanAsync(string? requestedHandle, CancellationToken cancellationToken)
    {
        var plans = await ListPlansAsync(cancellationToken);

        if (requestedHandle is not null)
        {
            var match = plans.FirstOrDefault(p =>
                string.Equals(p.Handle, requestedHandle, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                throw new SubscriptionPlanNotFoundException(requestedHandle);
            }

            if (match.RequiresPaymentMethod)
            {
                throw new PaymentMethodRequiredException(requestedHandle);
            }

            return match;
        }

        // No handle supplied: pick the highest-priced plan that can be subscribed without a card.
        // This is deterministic across catalogs and avoids hard-coded handles in the app.
        var eligible = plans.Where(p => p.CanSubscribeWithoutPaymentMethod).ToList();
        if (eligible.Count == 0)
        {
            throw new MaxioConfigurationException(
                "The configured Maxio product family has no plan that can be subscribed without a payment method.");
        }

        return eligible.OrderByDescending(p => p.PriceInCents)
                       .ThenBy(p => p.Handle, StringComparer.Ordinal)
                       .First();
    }

    private async Task<MaxioPricePoint?> GetDefaultPricePointAsync(int productId, CancellationToken cancellationToken)
    {
        var response = await _client.GetAsync<MaxioPricePointsResponse>(
            $"products/{productId}/price_points.json?per_page=200", cancellationToken);

        return response?.PricePoints
                   .Where(point => point.ArchivedAt is null)
                   .OrderBy(point => point.Type == "default" ? 0 : point.Type == "catalog" ? 1 : 2)
                   .FirstOrDefault();
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product, MaxioPricePoint? pricePoint)
    {
        var cents = pricePoint?.PriceInCents ?? product.PriceInCents;
        return new SubscriptionPlanDto
        {
            Handle = product.Handle!,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = cents,
            Price = ToMajorUnits(cents),
            Interval = pricePoint?.Interval ?? product.Interval,
            IntervalUnit = pricePoint?.IntervalUnit ?? product.IntervalUnit,
            PricePointHandle = pricePoint?.Handle,
            RequiresPaymentMethod = product.RequireCreditCard,
            TrialInterval = pricePoint?.TrialInterval,
            TrialIntervalUnit = pricePoint?.TrialIntervalUnit
        };
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string normalizedUser, string reference, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = DeriveNames(normalizedUser);
        try
        {
            var created = await _client.PostAsync<MaxioCustomerResponse>(
                "customers.json",
                new
                {
                    customer = new
                    {
                        first_name = firstName,
                        last_name = lastName,
                        email = normalizedUser,
                        reference
                    }
                },
                Guid.NewGuid().ToString("N"),
                cancellationToken);

            return created.Customer
                   ?? throw new MaxioApiException(HttpStatusCode.OK, "customers.json", new[] { "no customer in response" });
        }
        catch (MaxioApiException ex) when (IsReferenceConflict(ex))
        {
            // Another concurrent request (or a retried request with the same uniqueness token) won.
            var raced = await FindCustomerAsync(reference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogInformation("Reused Maxio customer {CustomerId} created by a concurrent request.", raced.Id);
                return raced;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await _client.GetAsync<MaxioCustomerResponse>(
            $"customers/lookup.json?reference={Encode(reference)}", cancellationToken);
        return response?.Customer;
    }

    private async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await _client.GetAsync<MaxioSubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Encode(reference)}", cancellationToken);
        return response?.Subscription;
    }

    private async Task<(MaxioSubscription Subscription, bool Created)> CreateSubscriptionAsync(
        int customerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                // Remittance (invoice) billing avoids a card capture/3-DS step: an invoice is
                // generated at renewal and payment is recorded outside this app.
                return (await PostSubscriptionAsync(
                    customerId, planHandle, reference, "remittance", cancellationToken), true);
            }
            catch (MaxioApiException ex) when (IsLegacyPaymentMethodError(ex))
            {
                // Legacy Statements sites use "invoice" instead of "remittance".
                _logger.LogInformation("Maxio site rejected remittance billing; retrying with invoice billing.");
                return (await PostSubscriptionAsync(
                    customerId, planHandle, reference, "invoice", cancellationToken), true);
            }
        }
        catch (MaxioApiException ex) when (IsReferenceConflict(ex))
        {
            var raced = await FindSubscriptionAsync(reference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogInformation("Reused Maxio subscription {SubscriptionId} created by a concurrent request.", raced.Id);
                return (raced, false);
            }

            throw;
        }
    }

    private async Task<MaxioSubscription> PostSubscriptionAsync(
        int customerId, string planHandle, string reference, string paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var response = await _client.PostAsync<MaxioSubscriptionResponse>(
            "subscriptions.json",
            new
            {
                subscription = new
                {
                    customer_id = customerId,
                    product_handle = planHandle,
                    reference,
                    payment_collection_method = paymentCollectionMethod
                }
            },
            Guid.NewGuid().ToString("N"),
            cancellationToken);

        return response.Subscription
               ?? throw new MaxioApiException(HttpStatusCode.OK, "subscriptions.json", new[] { "no subscription in response" });
    }

    private static bool IsLegacyPaymentMethodError(MaxioApiException exception) =>
        exception.StatusCode == HttpStatusCode.UnprocessableEntity &&
        exception.Errors.Any(e => e.Contains("payment_collection_method", StringComparison.OrdinalIgnoreCase));

    private static bool IsReferenceConflict(MaxioApiException exception) =>
        exception.IsDuplicate ||
        (exception.StatusCode == HttpStatusCode.UnprocessableEntity &&
         exception.Errors.Any(e => e.Contains("reference", StringComparison.OrdinalIgnoreCase)));

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription)
    {
        var cents = subscription.ProductPriceInCents > 0
            ? subscription.ProductPriceInCents
            : subscription.CurrentBillingAmountInCents;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            State = subscription.State,
            PriceInCents = cents,
            Price = ToMajorUnits(cents),
            Currency = string.IsNullOrWhiteSpace(subscription.Currency) ? null : subscription.Currency,
            Interval = subscription.Product?.Interval ?? 0,
            IntervalUnit = subscription.Product?.IntervalUnit ?? string.Empty,
            PricePointId = subscription.ProductPricePointId,
            NextBillingDateUtc = subscription.CurrentPeriodEndsAt,
            ActivatedAtUtc = subscription.ActivatedAt,
            CreatedAtUtc = subscription.CreatedAt,
            MaxioCustomerId = subscription.Customer?.Id
        };
    }

    private static decimal ToMajorUnits(long cents) => Math.Round(cents / 100m, 2, MidpointRounding.AwayFromZero);

    private static string NormalizeUserName(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("A valid bearer token is required.");
        }

        return userName.Trim().ToLowerInvariant();
    }

    private static string CustomerReference(string normalizedUser) => CustomerReferencePrefix + normalizedUser;

    private static string SubscriptionReference(string normalizedUser, string planHandle) =>
        CustomerReference(normalizedUser) + SubscriptionReferencePart + planHandle.Trim().ToLowerInvariant();

    private static string Encode(string value) => Uri.EscapeDataString(value);

    private static (string FirstName, string LastName) DeriveNames(string email)
    {
        var localPart = email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '+', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "eShop";
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Customer";
        return (Capitalize(first), Capitalize(last));
    }

    private static string Capitalize(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];
}
