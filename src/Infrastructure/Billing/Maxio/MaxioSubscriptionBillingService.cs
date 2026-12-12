using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing, the system of record.
/// Nothing is cached or stored locally; every answer is read from Maxio.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Products per catalog page (the provider's maximum).</summary>
    public const int CatalogPageSize = 200;

    /// <summary>Backstop for the catalog walk; hitting it marks the catalog partial.</summary>
    public const int CatalogMaxPages = 10;

    /// <summary>Budget for a re-find after a write ran out of its own budget.</summary>
    private static readonly TimeSpan RecoveryBudget = TimeSpan.FromSeconds(15);

    /// <summary>Writes are never resent by the SDK; <see cref="Converge"/> owns recovery.</summary>
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly SemaphoreSlim _siteGate = new(1, 1);
    private CollectionMethod? _collectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    public Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Bounded(_settings.ReadBudget, cancellationToken, ReadCatalogAsync);

    public Task<CustomerSubscriptionList> ListSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var reference = MaxioCustomerReference.For(customer.UserName);
        return Bounded(_settings.ReadBudget, cancellationToken, async ct =>
        {
            var maxioCustomer = await FindCustomerAsync(reference, ct);
            if (maxioCustomer is null)
            {
                // No customer yet means no subscriptions; reading never creates anything.
                return new CustomerSubscriptionList(Array.Empty<CustomerSubscription>());
            }

            var subscriptions = await ListCustomerSubscriptionsAsync(RequireId(maxioCustomer), ct);
            return new CustomerSubscriptionList(subscriptions
                .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
                .Select(ToCustomerSubscription)
                .ToList());
        });
    }

    public Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest, "A plan handle is required.");
        }
        var handle = planHandle.Trim();
        var reference = MaxioCustomerReference.For(customer.UserName);

        // The subscribe flow contains writes: it runs on its own budget and deliberately ignores the
        // caller's cancellation, so a hang-up never cuts a write Maxio may already be carrying out —
        // the caller's retry then finds the record instead of creating a second one.
        return Bounded(_settings.WriteBudget, CancellationToken.None, async ct =>
        {
            // Cross-operation invariant: the plan must be one the configured family offers.
            var catalog = await ReadCatalogAsync(ct);
            var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
            if (plan is null)
            {
                throw catalog.IsPartial
                    ? new SubscriptionBillingException(BillingFailureKind.Unavailable,
                        "The plan catalog could not be read in full; try again later.")
                    : new SubscriptionBillingException(BillingFailureKind.InvalidRequest,
                        $"'{handle}' is not an available subscription plan.");
            }

            var collectionMethod = await GetInvoiceCollectionMethodAsync(ct);
            var maxioCustomer = await EnsureCustomerAsync(customer, reference, ct);
            var customerId = RequireId(maxioCustomer);

            var result = await _converge.Once(
                key: $"sub:{reference}:{handle}",
                find: c => FindLiveSubscriptionAsync(customerId, handle, c),
                write: c => CreateSubscriptionAsync(customerId, handle, collectionMethod, c),
                shouldRefind: IsAmbiguousWriteFailure,
                recoveryBudget: RecoveryBudget,
                cancellationToken: ct);

            _logger.LogInformation(
                "Maxio subscription {SubscriptionId} for customer {CustomerId}, plan {PlanHandle}: {Outcome}",
                result.Value.Id, customerId, handle, result.Outcome);

            return new SubscribeResult(ToCustomerSubscription(result.Value), result.Outcome != ConvergeOutcome.Found);
        });
    }

    // ---------------------------------------------------------------- catalog

    private async Task<SubscriptionPlanCatalog> ReadCatalogAsync(CancellationToken ct)
    {
        var familyId = "handle:" + _settings.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlan>();
        var complete = false;

        for (var page = 1; page <= CatalogMaxPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = familyId,
                    Page = page,
                    PerPage = CatalogPageSize,
                },
                cancellationToken: ct);

            foreach (var product in products.Select(p => p?.Product))
            {
                if (ToPlan(product) is { } plan)
                {
                    plans.Add(plan);
                }
            }

            if (products.Count < CatalogPageSize)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
        {
            _logger.LogWarning("Maxio catalog walk stopped at the {MaxPages}-page cap; the plan list is partial.", CatalogMaxPages);
        }

        return new SubscriptionPlanCatalog(plans, IsPartial: !complete);
    }

    private static SubscriptionPlan? ToPlan(Product? product)
    {
        // Offered = a live product with a handle that needs no payment method (this flow captures none).
        if (product is null
            || string.IsNullOrWhiteSpace(product.Handle)
            || product.ArchivedAt is not null
            || product.RequireCreditCard == true)
        {
            return null;
        }

        return new SubscriptionPlan(
            Handle: product.Handle,
            Name: string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
            Description: string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
            PriceInCents: product.PriceInCents ?? 0,
            IntervalLength: product.Interval ?? 1,
            IntervalUnit: product.IntervalUnit?.Value ?? "month");
    }

    // ---------------------------------------------------------------- customer

    private async Task<Customer> EnsureCustomerAsync(BillingCustomer customer, string reference, CancellationToken ct)
    {
        var result = await _converge.Once(
            key: $"cust:{reference}",
            find: c => FindCustomerAsync(reference, c),
            write: c => CreateCustomerAsync(customer, reference, c),
            shouldRefind: IsAmbiguousWriteFailure,
            recoveryBudget: RecoveryBudget,
            cancellationToken: ct);

        if (result.Outcome != ConvergeOutcome.Found)
        {
            _logger.LogInformation("Maxio customer {CustomerId}: {Outcome}", result.Value.Id, result.Outcome);
        }
        return result.Value;
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);

            var found = response.Customer;
            if (!string.Equals(found.Reference, reference, StringComparison.OrdinalIgnoreCase))
            {
                // Never act on a record that does not carry the key we asked for.
                throw new SubscriptionBillingException(BillingFailureKind.ProviderFailure,
                    "The billing provider returned an unexpected customer record.");
            }
            return found;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(BillingCustomer customer, string reference, CancellationToken ct)
    {
        var email = !string.IsNullOrWhiteSpace(customer.Email) ? customer.Email.Trim() : customer.UserName.Trim();
        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : email;

        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = "Customer",
                        Email = email,
                        Reference = reference,
                    },
                },
            },
            NoRetry,
            ct);

        return response.Customer;
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var responses = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct);

        return responses
            .Select(r => r?.Subscription)
            .Where(s => s is not null)
            .Select(s => s!)
            .ToList();
    }

    private async Task<Subscription?> FindLiveSubscriptionAsync(int customerId, string planHandle, CancellationToken ct)
    {
        var subscriptions = await ListCustomerSubscriptionsAsync(customerId, ct);
        return subscriptions
            .Where(s => string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal) && IsLive(s.State))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string planHandle,
        CollectionMethod collectionMethod, CancellationToken ct)
    {
        var response = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        // No payment method is captured in this flow, so the subscription is invoiced
                        // (the shopper pays the invoice) instead of auto-charged — an automatic
                        // subscription with no card on file fails its signup charge.
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            NoRetry,
            ct);

        // A 2xx without a subscription is an unknown outcome: Converge settles it by re-finding.
        return response.Subscription ?? throw new UnreadableWriteResultException();
    }

    /// <summary>
    /// The invoice-based collection method valid for this site's invoicing architecture:
    /// <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on legacy statement sites.
    /// Read from the site once per process (the architecture is a site-level setting); a failed read
    /// is not cached.
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        if (_collectionMethod is { } known)
        {
            return known;
        }

        await _siteGate.WaitAsync(ct);
        try
        {
            if (_collectionMethod is null)
            {
                var site = await _client.Sites.ReadSite(cancellationToken: ct);
                // Unreported counts as Relationship Invoicing, the current architecture.
                _collectionMethod = site.Site.RelationshipInvoicingEnabled == false
                    ? CollectionMethod.Invoice
                    : CollectionMethod.Remittance;
            }
            return _collectionMethod;
        }
        finally
        {
            _siteGate.Release();
        }
    }

    /// <summary>
    /// A subscription in one of these states blocks a duplicate. Ended ones (canceled, expired, never
    /// created) do not, so a shopper can subscribe again. Unknown states count as live, so an
    /// undeclared value can never cause a duplicate.
    /// </summary>
    internal static bool IsLive(SubscriptionState? state) =>
        state is null
        || !(state == SubscriptionState.Canceled
             || state == SubscriptionState.Expired
             || state == SubscriptionState.FailedToCreate);

    private static CustomerSubscription ToCustomerSubscription(Subscription s) => new(
        SubscriptionId: s.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
        PlanHandle: s.Product?.Handle,
        PlanName: s.Product?.Name,
        PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
        Currency: s.Currency,
        IntervalLength: s.Product?.Interval,
        IntervalUnit: s.Product?.IntervalUnit?.Value,
        State: s.State?.Value ?? "unknown",
        // The next regularly scheduled charge; falls back to the next assessment attempt.
        NextBillingAt: s.CurrentPeriodEndsAt ?? s.NextAssessmentAt,
        CreatedAt: s.CreatedAt);

    private static int RequireId(Customer customer) =>
        customer.Id ?? throw new SubscriptionBillingException(BillingFailureKind.ProviderFailure,
            "The billing provider returned a customer without an id.");

    // ---------------------------------------------------------------- boundary

    /// <summary>
    /// Write failures after which the provider may hold the record anyway (it exists already, is
    /// taken, or the call landed before the connection died): settle them by finding again.
    /// </summary>
    private static bool IsAmbiguousWriteFailure(Exception ex) =>
        ex is SdkConnectionException          // includes SdkTimeoutException
        || ex is ApiException                 // any answered refusal, incl. an unreadable body
        || ex is UnreadableWriteResultException;

    /// <summary>
    /// The one place a whole call is bounded and SDK failures become <see cref="SubscriptionBillingException"/>.
    /// </summary>
    private async Task<T> Bounded<T>(TimeSpan budget, CancellationToken callerToken, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw; // the caller went away: not a provider failure
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning("Maxio call exceeded its {Budget} budget.", budget);
            throw new SubscriptionBillingException(BillingFailureKind.Timeout,
                "The billing provider did not answer in time. Please try again.", innerException: ex);
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (Exception ex) when (Translate(ex) is { } translated)
        {
            throw translated;
        }
    }

    private SubscriptionBillingException? Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<ListProductsForProductFamilyError> e:
                return e.Error.Match(
                    onString: _ =>
                    {
                        _logger.LogError(e, "Maxio product family from Maxio:ProductFamilyHandle was not found (HTTP {Status}).", (int)e.StatusCode);
                        return new SubscriptionBillingException(BillingFailureKind.ProviderFailure,
                            "The subscription plan catalog is not available.", innerException: e);
                    },
                    otherwise: raw => FromStatus(e, Describe(raw)));

            case ApiException<CreateCustomerError> e:
                return e.Error.Match(
                    onCustomerErrorResponse1: body => FromStatus(e, CustomerErrors(body)),
                    otherwise: raw => FromStatus(e, Describe(raw)));

            case ApiException<CreateSubscriptionError> e:
                return e.Error.Match(
                    onErrorListResponse1: body => FromStatus(e, body.Errors),
                    otherwise: raw => FromStatus(e, Describe(raw)));

            case ApiException<RawError> e:
                return FromStatus(e, Describe(e.Error));

            case ResponseDeserializationException e:
                _logger.LogError(e, "Maxio returned a body that did not match {TargetType} (HTTP {Status}).", e.TargetType.Name, (int)e.StatusCode);
                return (int)e.StatusCode is >= 400 and < 500
                    ? FromStatus(e, Array.Empty<string>())
                    : new SubscriptionBillingException(BillingFailureKind.ProviderFailure,
                        "The billing provider returned a response that could not be processed.", innerException: e);

            case ApiException e:
                return FromStatus(e, Array.Empty<string>());

            case SdkTimeoutException e:
                _logger.LogWarning(e, "Maxio did not answer within {Timeout}.", e.Timeout);
                return new SubscriptionBillingException(BillingFailureKind.Timeout,
                    "The billing provider did not answer in time. Please try again.", innerException: e);

            case SdkConnectionException e:
                _logger.LogWarning(e, "Maxio could not be reached.");
                return new SubscriptionBillingException(BillingFailureKind.ProviderFailure,
                    "The billing provider could not be reached. Please try again.", innerException: e);

            case AuthSchemeException e:
                _logger.LogError(e, "Maxio credentials are missing or could not be applied.");
                return new SubscriptionBillingException(BillingFailureKind.ProviderFailure,
                    "Billing is temporarily unavailable.", innerException: e);

            case UnreadableWriteResultException e:
                return new SubscriptionBillingException(BillingFailureKind.ProviderFailure,
                    "The billing provider returned an incomplete response. Please try again.", innerException: e);

            default:
                return null;
        }
    }

    private SubscriptionBillingException FromStatus(ApiException ex, IReadOnlyList<string> details)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning(ex, "Maxio refused a call with HTTP {Status}: {Details}", status, string.Join("; ", details));

        return status switch
        {
            // Our credentials, our site, or our catalog configuration — not the caller's to fix.
            401 or 403 or 404 => new SubscriptionBillingException(BillingFailureKind.ProviderFailure,
                "Billing is temporarily unavailable.", innerException: ex),
            // Our quota.
            429 => new SubscriptionBillingException(BillingFailureKind.Unavailable,
                "The billing provider is busy. Please try again shortly.", innerException: ex),
            // The provider rejected the request on its merits; its messages are safe to relay.
            >= 400 and < 500 => new SubscriptionBillingException(BillingFailureKind.Rejected,
                "The billing provider rejected the request.", details, ex),
            _ => new SubscriptionBillingException(BillingFailureKind.ProviderFailure,
                "The billing provider failed to process the request.", innerException: ex),
        };
    }

    private static IReadOnlyList<string> CustomerErrors(CustomerErrorResponse1 body) =>
        body.Errors is null
            ? Array.Empty<string>()
            : body.Errors.Match<IReadOnlyList<string>>(
                onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer },
                onListOfString: list => list,
                otherwise: _ => Array.Empty<string>());

    private static IReadOnlyList<string> Describe(RawError raw)
    {
        string text;
        try
        {
            text = raw.ReadAsString();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }
        return new[] { text.Length > 300 ? text[..300] : text };
    }

    /// <summary>A write answered 2xx but without the record it should carry.</summary>
    private sealed class UnreadableWriteResultException : Exception
    {
        public UnreadableWriteResultException()
            : base("Maxio answered the write without the created record.")
        {
        }
    }
}
