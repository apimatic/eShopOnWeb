using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// Subscription billing with Maxio Advanced Billing as the system of record. Nothing is stored locally:
/// customers and subscriptions are found by deterministic references (<see cref="MaxioReferences"/>), and
/// both writes converge on them through <see cref="SubscriptionConverge"/>.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Bound on one HTTP attempt (set on the SDK client).</summary>
    public static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Total budget for a read-only request, retries and backoff included; also cut short if the caller goes away.</summary>
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(45);

    /// <summary>Total budget for the write phase of a subscribe; deliberately not tied to the caller's connection.</summary>
    internal static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(60);

    /// <summary>Budget for the lookup that settles a failed or interrupted write.</summary>
    internal static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(20);

    internal const int PlansPerPage = 200;   // the provider's maximum page size
    internal const int MaxPlanPages = 10;    // cap: 2,000 products; beyond it the catalog is reported truncated

    private readonly MaxioAdvancedBillingClient _client;
    private readonly SubscriptionConverge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private volatile CollectionMethod? _collectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        SubscriptionConverge converge,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings.Value;
        _logger = logger;
    }

    private string ProductFamilyId => "handle:" + _settings.ProductFamilyHandle!.Trim();

    public async Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        using var budget = ReadBudgetFor(cancellationToken);
        return await GuardAsync(() => ReadCatalogAsync(budget.Token), budget.Token, cancellationToken, "list plans");
    }

    public async Task<SubscriptionDetails> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(SubscriptionBillingFailure.UnknownPlan, "A plan handle is required.");
        }

        planHandle = planHandle.Trim();
        var customerReference = MaxioReferences.ForCustomer(subscriber.UserName);
        var subscriptionReference = MaxioReferences.ForSubscription(customerReference, planHandle);
        using var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["CustomerReference"] = customerReference,
            ["PlanHandle"] = planHandle,
        });

        // 1. The plan must be one this store offers: the configured family's current products.
        CollectionMethod collectionMethod;
        using (var readBudget = ReadBudgetFor(cancellationToken))
        {
            collectionMethod = await GuardAsync(() => InvoiceCollectionMethodAsync(readBudget.Token), readBudget.Token, cancellationToken, "read site");
            var catalog = await GuardAsync(() => ReadCatalogAsync(readBudget.Token), readBudget.Token, cancellationToken, "validate plan");
            if (!catalog.Plans.Any(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal)))
            {
                if (catalog.Truncated)
                {
                    throw new SubscriptionBillingException(SubscriptionBillingFailure.CatalogIncomplete,
                        "The plan catalog could not be read completely; try again later.");
                }

                throw new SubscriptionBillingException(SubscriptionBillingFailure.UnknownPlan,
                    $"'{planHandle}' is not an available subscription plan.");
            }
        }

        // 2–3. Writes run on their own budget, not the caller's connection: a hang-up must not cut a write
        // the provider may already be carrying out — the caller's retry then finds the record.
        using var writeBudget = new CancellationTokenSource(WriteBudget);
        var token = writeBudget.Token;

        var customer = await GuardAsync(
            () => _converge.OnceAsync(
                customerReference,
                find: ct => FindCustomerAsync(customerReference, ct),
                write: ct => CreateCustomerAsync(subscriber, customerReference, ct),
                refind: null,
                SettleBudget,
                token),
            token, CancellationToken.None, "ensure customer");
        _logger.LogInformation("Maxio customer {CustomerId} {Outcome}", customer.Value.Id, customer.Created ? "created" : "found");

        var subscription = await GuardAsync(
            () => _converge.OnceAsync(
                subscriptionReference,
                find: ct => FindSubscriptionAsync(subscriptionReference, customerReference, planHandle, ct),
                write: ct => CreateSubscriptionAsync(customerReference, planHandle, subscriptionReference, collectionMethod, ct),
                refind: ct => FindSubscriptionThoroughlyAsync(subscriptionReference, customerReference, planHandle, customer.Value.Id, ct),
                SettleBudget,
                token),
            token, CancellationToken.None, "ensure subscription");

        var details = ToDetails(subscription.Value);
        _logger.LogInformation("Maxio subscription {SubscriptionId} {Outcome}; state {State}",
            details.Id, subscription.Created ? "created" : "found", details.State);
        return details;
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var customerReference = MaxioReferences.ForCustomer(userName);
        using var budget = ReadBudgetFor(cancellationToken);
        return await GuardAsync(async () =>
        {
            var customer = await FindCustomerAsync(customerReference, budget.Token);
            if (customer?.Id is not { } customerId)
            {
                return (IReadOnlyList<SubscriptionDetails>)Array.Empty<SubscriptionDetails>();
            }

            var subscriptions = await _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: budget.Token);

            return subscriptions
                .Select(r => r?.Subscription)
                .Where(s => s is not null)
                .Select(s => ToDetails(s!))
                .OrderByDescending(d => d.CreatedAt)
                .ToList();
        }, budget.Token, cancellationToken, "list subscriptions");
    }

    // ---- Catalog -------------------------------------------------------------------------------

    private async Task<SubscriptionPlanCatalog> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = ProductFamilyId,
                    Page = page,
                    PerPage = PlansPerPage,
                },
                cancellationToken: cancellationToken);

            foreach (var product in products.Select(r => r?.Product))
            {
                // Archived products are no longer offered; a product without a handle cannot be subscribed to by handle.
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle!,
                    product.Name ?? product.Handle!,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (products.Count < PlansPerPage)
            {
                return new SubscriptionPlanCatalog(plans, Truncated: false);
            }
        }

        _logger.LogWarning("Product family {ProductFamily} has more than {MaxProducts} products; the plan list is truncated",
            _settings.ProductFamilyHandle, MaxPlanPages * PlansPerPage);
        return new SubscriptionPlanCatalog(plans, Truncated: true);
    }

    // ---- Site ----------------------------------------------------------------------------------

    /// <summary>
    /// The storefront has no card-capture step, and Maxio refuses an automatic-collection signup for a paid
    /// plan with no payment method on file. Subscriptions are therefore billed by invoice, using the value the
    /// site's architecture accepts: <c>remittance</c> with Relationship Invoicing, <c>invoice</c> on legacy
    /// Statements sites. The architecture is read once per process (a duplicate first read is harmless).
    /// </summary>
    private async Task<CollectionMethod> InvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_collectionMethod is { } known)
        {
            return known;
        }

        var site = (await _client.Sites.ReadSite(cancellationToken: cancellationToken)).Site;
        CollectionMethod method;
        if (site.RelationshipInvoicingEnabled is null)
        {
            // Relationship Invoicing is the current architecture; legacy sites report false explicitly.
            _logger.LogWarning("Maxio site does not report its invoicing architecture; assuming Relationship Invoicing");
            method = CollectionMethod.Remittance;
        }
        else
        {
            method = site.RelationshipInvoicingEnabled.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        }

        _collectionMethod = method;
        return method;
    }

    // ---- Customer ------------------------------------------------------------------------------

    private async Task<Customer?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = customerReference },
                cancellationToken: cancellationToken);
            // A match carries the key we sent; anything else is not this user's customer.
            return string.Equals(response.Customer.Reference, customerReference, StringComparison.Ordinal)
                ? response.Customer
                : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(Subscriber subscriber, string customerReference, CancellationToken cancellationToken)
    {
        var (firstName, lastName) = NamesFor(subscriber);
        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = subscriber.Email,
                        Reference = customerReference,
                    },
                },
            },
            cancellationToken: cancellationToken);
        return response.Customer;
    }

    /// <summary>The identity store keeps no personal names; derive a readable one from the email local part.</summary>
    private static (string FirstName, string LastName) NamesFor(Subscriber subscriber)
    {
        var source = string.IsNullOrWhiteSpace(subscriber.Email) ? subscriber.UserName : subscriber.Email;
        var at = source.IndexOf('@');
        var local = (at > 0 ? source[..at] : source).Trim();
        return (string.IsNullOrEmpty(local) ? "eShop" : local, "Shopper");
    }

    // ---- Subscription --------------------------------------------------------------------------

    private async Task<Subscription?> FindSubscriptionAsync(
        string subscriptionReference, string customerReference, string planHandle, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = subscriptionReference },
                cancellationToken: cancellationToken);
            return IsTheSubscription(response.Subscription, subscriptionReference, customerReference, planHandle)
                ? response.Subscription
                : null;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null; // 404: no subscription holds this reference
        }
    }

    /// <summary>The settling lookup: the reference lookup, then the customer's own list on the same key.</summary>
    private async Task<Subscription?> FindSubscriptionThoroughlyAsync(
        string subscriptionReference, string customerReference, string planHandle, int? customerId, CancellationToken cancellationToken)
    {
        if (await FindSubscriptionAsync(subscriptionReference, customerReference, planHandle, cancellationToken) is { } found)
        {
            return found;
        }

        if (customerId is not { } id)
        {
            return null;
        }

        var all = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = id },
            cancellationToken: cancellationToken);
        return all
            .Select(r => r?.Subscription)
            .FirstOrDefault(s => IsTheSubscription(s, subscriptionReference, customerReference, planHandle));
    }

    private static bool IsTheSubscription(Subscription? subscription, string subscriptionReference, string customerReference, string planHandle) =>
        subscription is not null
        && string.Equals(subscription.Reference, subscriptionReference, StringComparison.Ordinal)
        // Customer/product are checked when the provider includes them; the reference already encodes both.
        && (subscription.Customer?.Reference is null || string.Equals(subscription.Customer.Reference, customerReference, StringComparison.Ordinal))
        && (subscription.Product?.Handle is null || string.Equals(subscription.Product.Handle, planHandle, StringComparison.Ordinal));

    private async Task<Subscription> CreateSubscriptionAsync(
        string customerReference, string planHandle, string subscriptionReference, CollectionMethod collectionMethod,
        CancellationToken cancellationToken)
    {
        var response = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerReference = customerReference,
                        Reference = subscriptionReference,
                        // This storefront captures no card, so subscriptions are billed by invoice (see InvoiceCollectionMethodAsync).
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            cancellationToken: cancellationToken);

        // A 2xx without the record is an unknown outcome: let the converge re-read settle it.
        return response.Subscription
            ?? throw new UnknownWriteOutcomeException("CreateSubscription returned no subscription record.");
    }

    private static SubscriptionDetails ToDetails(Subscription s)
    {
        var state = s.State?.Value;
        var ended = s.State is { } st && (st == SubscriptionState.Canceled || st == SubscriptionState.Expired);
        return new SubscriptionDetails(
            Id: s.Id ?? 0,
            Reference: s.Reference,
            PlanHandle: s.Product?.Handle,
            PlanName: s.Product?.Name,
            PriceInCents: s.ProductPriceInCents ?? s.Product?.PriceInCents,
            Currency: s.Currency,
            Interval: s.Product?.Interval,
            IntervalUnit: s.Product?.IntervalUnit?.Value,
            State: state,
            // When the next charge is attempted; it differs from the period end after a failed renewal.
            NextBillingAt: ended ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt: s.CurrentPeriodEndsAt,
            CreatedAt: s.CreatedAt);
    }

    // ---- Budgets and the error boundary --------------------------------------------------------

    private static CancellationTokenSource ReadBudgetFor(CancellationToken caller)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(ReadBudget);
        return cts;
    }

    /// <summary>
    /// The one place SDK failures become <see cref="SubscriptionBillingException"/>s. Typed error bodies are
    /// read in their own operation's arm; the caller's own cancellation passes through untouched.
    /// </summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> call, CancellationToken budget, CancellationToken caller, string operation)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionBillingException)
        {
            throw;
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ex.Error.Match(
                onErrorListResponse1: body => body.Errors,
                otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());
            throw Refused(ex, operation, errors);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var errors = ex.Error.Match(
                onCustomerErrorResponse1: body => body.Errors?.Match(
                    onCustomerError: e => e.Customer is null ? Array.Empty<string>() : new[] { e.Customer },
                    onListOfString: list => list,
                    otherwise: _ => Array.Empty<string>()) ?? Array.Empty<string>(),
                otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());
            throw Refused(ex, operation, errors);
        }
        catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The configured family does not exist on this site: a deployment fault, not the caller's.
            _logger.LogError(ex, "Maxio product family {ProductFamily} was not found ({Operation})", _settings.ProductFamilyHandle, operation);
            throw new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                "Subscription plans are not available right now.", innerException: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response ({Operation}, HTTP {Status})", operation, (int)ex.StatusCode);
            throw new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                "The billing provider returned a response that could not be processed.", innerException: ex);
        }
        catch (ApiException ex)
        {
            // Every other provider answer: Case B RawError bodies and typed errors not handled above.
            throw Refused(ex, operation, Array.Empty<string>());
        }
        catch (UnknownWriteOutcomeException ex)
        {
            _logger.LogError(ex, "Maxio write outcome unknown and not found on re-read ({Operation})", operation);
            throw new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                "The billing provider returned an incomplete response; try again.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio could not be reached ({Operation})", operation);
            throw new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                "The billing provider is not reachable right now; try again.", innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied ({Operation})", operation);
            throw new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                "The billing provider is not available right now.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio call exceeded its time budget ({Operation})", operation);
            throw new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                "The billing provider did not answer in time; try again.", innerException: ex);
        }
    }

    private SubscriptionBillingException Refused(ApiException ex, string operation, IReadOnlyList<string> errors)
    {
        var status = (int)ex.StatusCode;
        switch (status)
        {
            case 401 or 403:
                _logger.LogError(ex, "Maxio rejected our credentials ({Operation}, HTTP {Status})", operation, status);
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                    "The billing provider is not available right now.", innerException: ex);
            case 429:
                _logger.LogWarning(ex, "Maxio throttled the request ({Operation})", operation);
                return new SubscriptionBillingException(SubscriptionBillingFailure.Throttled,
                    "The billing provider is busy; try again shortly.", innerException: ex);
            case >= 400 and < 500:
                _logger.LogError(ex, "Maxio refused the request ({Operation}, HTTP {Status}): {ProviderErrors}",
                    operation, status, string.Join("; ", errors));
                return new SubscriptionBillingException(SubscriptionBillingFailure.Rejected,
                    "The billing provider refused the request.", errors, ex);
            default:
                _logger.LogError(ex, "Maxio failed ({Operation}, HTTP {Status})", operation, status);
                return new SubscriptionBillingException(SubscriptionBillingFailure.ProviderUnavailable,
                    "The billing provider is not available right now; try again.", innerException: ex);
        }
    }
}
