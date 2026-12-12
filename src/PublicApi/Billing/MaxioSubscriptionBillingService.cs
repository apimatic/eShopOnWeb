using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing, the billing system of record.
/// No billing state is stored locally: every repeat, race, restart or dropped call is settled against Maxio's own
/// records (customer by <c>reference</c>, subscription by customer + catalog membership).
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    internal const int CatalogPageSize = 200;          // Maxio's maximum per_page
    internal const int CatalogMaxPages = 5;            // backstop: 1 000 plans
    internal const int CustomerSubscriptionsCap = 20;  // a list this long may have been capped server-side (unverified)
    internal const int SubscriptionsPageSize = 200;
    internal const int SubscriptionsMaxPages = 5;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly SemaphoreSlim _siteGate = new(1, 1);
    private volatile SiteFacts? _siteFacts;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        KeyedTurns turns,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _turns = turns;
        _logger = logger;
    }

    private string FamilyHandle => _settings.ProductFamilyHandle!.Trim();

    // ---------------------------------------------------------------- public surface

    public async Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        using var budget = ReadBudget(cancellationToken);
        try
        {
            return await ReadCatalogAsync(await TryGetSiteCurrencyAsync(budget.Token), budget.Token);
        }
        catch (Exception ex) when (Translate(ex, "list plans", cancellationToken) is { } billing)
        {
            throw billing;
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(shopper);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailureKind.PlanNotOffered, "A plan handle is required.");
        }

        var reference = CustomerReference(shopper.UserName);
        try
        {
            // 1. The plan must be one this catalog offers (cross-operation invariant: CreateSubscription <- ListProductsForProductFamily).
            SubscriptionPlanCatalog catalog;
            CollectionMethod collectionMethod;
            using (var readBudget = ReadBudget(cancellationToken))
            {
                var site = await GetSiteFactsAsync(readBudget.Token);
                collectionMethod = InvoiceCollectionMethodFor(site);
                catalog = await ReadCatalogAsync(site.Currency, readBudget.Token);
            }

            var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                if (!catalog.IsComplete)
                {
                    throw new BillingException(BillingFailureKind.Unavailable,
                        "The plan catalog could not be read completely, so the plan could not be verified. Please retry.");
                }

                throw new BillingException(BillingFailureKind.PlanNotOffered, $"'{planHandle}' is not an available subscription plan.");
            }

            var catalogHandles = catalog.Plans.Select(p => p.Handle).ToHashSet(StringComparer.Ordinal);

            // 2. One turn per shopper in this process; Maxio's records settle everything else.
            using var turn = await _turns.EnterAsync(reference, cancellationToken);

            // The writes run on their own budget, NOT the caller's abort token: a caller that hangs up must not cut a
            // write Maxio may already be carrying out — its retry then finds the record.
            using var writeBudget = new CancellationTokenSource(_settings.WriteBudget);

            var (customer, customerCreated) = await ConvergeAsync(
                "customer",
                ct => FindCustomerAsync(reference, ct),
                ct => CreateCustomerAsync(reference, shopper, ct),
                writeBudget.Token);
            if (customerCreated)
            {
                _logger.LogInformation("Created Maxio customer {CustomerId} for reference {CustomerReference}.", customer.Id, reference);
            }

            var customerId = customer.Id!.Value;
            var (subscription, created) = await ConvergeAsync(
                "subscription",
                ct => FindLiveSubscriptionAsync(customerId, plan.Handle, catalogHandles, ct),
                ct => CreateSubscriptionAsync(customerId, plan.Handle, collectionMethod, catalogHandles, ct),
                writeBudget.Token);

            var result = ToCustomerSubscription(subscription);
            _logger.LogInformation(
                "Subscribe {Outcome}: Maxio subscription {SubscriptionId} ({PlanHandle}, state {State}) for customer {CustomerId}.",
                created ? "created" : "found-existing", result.Id, result.PlanHandle, result.State, customerId);
            return new SubscribeResult(result, created);
        }
        catch (Exception ex) when (Translate(ex, "subscribe", cancellationToken) is { } billing)
        {
            throw billing;
        }
    }

    public async Task<CustomerSubscriptionList> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var reference = CustomerReference(userName);
        using var budget = ReadBudget(cancellationToken);
        try
        {
            var customer = await FindCustomerAsync(reference, budget.Token);
            if (customer is null)
            {
                return new CustomerSubscriptionList(Array.Empty<CustomerSubscription>(), IsComplete: true);
            }

            var (subscriptions, complete) = await ListCustomerSubscriptionsAsync(customer.Id!.Value, budget.Token);

            HashSet<string>? catalogHandles = null;
            if (subscriptions.Any(s => s.Product?.ProductFamily?.Handle is null))
            {
                // Only when Maxio omitted the product family: fall back to catalog membership.
                var catalog = await ReadCatalogAsync(currency: null, budget.Token);
                catalogHandles = catalog.Plans.Select(p => p.Handle).ToHashSet(StringComparer.Ordinal);
                complete &= catalog.IsComplete;
            }

            var mine = subscriptions
                .Where(s => s.Id is not null && InCatalog(s, catalogHandles))
                .OrderByDescending(s => s.CreatedAt)
                .Select(ToCustomerSubscription)
                .ToList();
            return new CustomerSubscriptionList(mine, complete);
        }
        catch (Exception ex) when (Translate(ex, "list subscriptions", cancellationToken) is { } billing)
        {
            throw billing;
        }
    }

    /// <summary>
    /// The Maxio customer <c>reference</c> standing for an eShopOnWeb user: stable across restarts (the user name is;
    /// Identity ids are not on the in-memory store) and free of personal data, so it can appear in URLs and logs.
    /// </summary>
    public static string CustomerReference(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required.", nameof(userName));
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return "eshop-" + Convert.ToHexString(digest, 0, 16).ToLowerInvariant();
    }

    // ---------------------------------------------------------------- converge

    /// <summary>
    /// find → found is the success → else write → on a refusal, a dropped connection, a timeout or an unreadable reply,
    /// find again and answer with what Maxio holds; the original error stands only when that find comes back empty.
    /// </summary>
    private async Task<(T Value, bool Created)> ConvergeAsync<T>(
        string what,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken budget) where T : class
    {
        if (await find(budget) is { } existing)
        {
            return (existing, false);
        }

        try
        {
            return (await write(budget), true);
        }
        catch (Exception ex) when (MayHaveLandedOrBeenTaken(ex, budget))
        {
            _logger.LogWarning("Creating the Maxio {What} did not return cleanly ({Reason}); re-reading Maxio to settle the outcome.",
                what, Describe(ex));

            // A fresh, short bound: the write budget may be what just ran out.
            using var settle = new CancellationTokenSource(_settings.AttemptTimeout * 2);
            T? landed;
            try
            {
                landed = await find(settle.Token);
            }
            catch (Exception findEx) when (findEx is not BillingException)
            {
                _logger.LogWarning(findEx, "Re-reading the Maxio {What} after an ambiguous write failed; the outcome is unknown.", what);
                throw new BillingException(BillingFailureKind.Unavailable,
                    "The billing system did not confirm the request. It is safe to repeat it.", innerException: ex);
            }

            if (landed is not null)
            {
                _logger.LogInformation("The Maxio {What} exists after the ambiguous write; answering with it.", what);
                // A transport failure means our own write most likely landed; a refusal means another request made it.
                return (landed, ex is SdkConnectionException or OperationCanceledException);
            }

            throw;
        }
    }

    private static bool MayHaveLandedOrBeenTaken(Exception ex, CancellationToken budget) => ex switch
    {
        AuthSchemeException => false,                                               // our configuration; nothing was sent
        ApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => false,
        SdkException => true,                                                       // refusals (exists/taken/in progress), 5xx, unreadable replies, transport, timeouts
        OperationCanceledException => budget.IsCancellationRequested,               // our write budget ran out mid-call
        _ => false,
    };

    // ---------------------------------------------------------------- customer

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer holds this reference yet
        }

        return AcceptCustomer(response.Customer, reference);
    }

    private async Task<Customer> CreateCustomerAsync(string reference, BillingShopper shopper, CancellationToken cancellationToken)
    {
        var email = shopper.Email.Trim();
        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : shopper.UserName.Trim();

        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = "Shopper",
                        Email = email,
                        Reference = reference, // Maxio holds one customer per reference: the idempotency key of this write
                    },
                },
            },
            cancellationToken: cancellationToken);

        return AcceptCustomer(response.Customer, reference);
    }

    private static Customer AcceptCustomer(Customer customer, string reference)
    {
        // Only the customer holding exactly our reference, with an id, stands for this user.
        if (customer.Id is null || !string.Equals(customer.Reference, reference, StringComparison.Ordinal))
        {
            throw new BillingException(BillingFailureKind.InvalidResponse,
                "The billing system returned a customer record that does not match this account.");
        }

        return customer;
    }

    // ---------------------------------------------------------------- subscription

    private async Task<Subscription?> FindLiveSubscriptionAsync(
        int customerId, string planHandle, IReadOnlySet<string> catalogHandles, CancellationToken cancellationToken)
    {
        var (subscriptions, complete) = await ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        var live = subscriptions
            .Where(s => s.Id is not null && IsLive(s.State) && InCatalog(s, catalogHandles))
            .OrderByDescending(s => s.CreatedAt)
            .ToList();

        var samePlan = live.FirstOrDefault(s => string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal));
        if (samePlan is not null)
        {
            return samePlan;
        }

        if (live.Count > 0)
        {
            var existing = ToCustomerSubscription(live[0]);
            throw new BillingException(BillingFailureKind.AlreadySubscribedToOtherPlan,
                $"You already have an active subscription to '{existing.PlanName ?? existing.PlanHandle}'. Changing plans is not supported here.")
            {
                ExistingSubscription = existing,
            };
        }

        if (!complete)
        {
            // Absence cannot be proven on a list that may be cut short: never create on a maybe.
            throw new BillingException(BillingFailureKind.Unavailable,
                "Your existing subscriptions could not be read completely. Please retry.");
        }

        return null;
    }

    private async Task<Subscription> CreateSubscriptionAsync(
        int customerId, string planHandle, CollectionMethod collectionMethod, IReadOnlySet<string> catalogHandles, CancellationToken cancellationToken)
    {
        var response = await _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,  // taken from the listed catalog, never the raw caller string
                        CustomerId = customerId,
                        // No card is captured: the shopper is invoiced instead of charged automatically.
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            cancellationToken: cancellationToken);

        if (response.Subscription?.Id is not null)
        {
            return response.Subscription;
        }

        // A success with no readable subscription: the write landed; read it back.
        return await FindLiveSubscriptionAsync(customerId, planHandle, catalogHandles, cancellationToken)
               ?? throw new BillingException(BillingFailureKind.InvalidResponse,
                   "The billing system accepted the subscription but did not return it.");
    }

    /// <summary>
    /// All of a customer's subscriptions. <c>Complete</c> is false when the result may be missing some.
    /// </summary>
    private async Task<(List<Subscription> Items, bool Complete)> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var rows = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: cancellationToken);

        var items = rows.Select(r => r.Subscription).OfType<Subscription>().ToList();
        if (rows.Count < CustomerSubscriptionsCap)
        {
            return (items, true);
        }

        // The per-customer list takes no paging members and may be capped: walk the paged list filtered by customer.
        var all = new List<Subscription>();
        for (var page = 1; page <= SubscriptionsMaxPages; page++)
        {
            var pageRows = await _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = SubscriptionsPageSize },
                cancellationToken: cancellationToken);

            all.AddRange(pageRows.Select(r => r.Subscription).OfType<Subscription>().Where(s => s.Customer?.Id is null || s.Customer.Id == customerId));
            if (pageRows.Count < SubscriptionsPageSize)
            {
                return (all, true);
            }
        }

        _logger.LogWarning("Subscriptions of Maxio customer {CustomerId} exceed {Cap} pages; the list is partial.", customerId, SubscriptionsMaxPages);
        return (all, false);
    }

    private bool InCatalog(Subscription subscription, IReadOnlySet<string>? catalogHandles)
    {
        var familyHandle = subscription.Product?.ProductFamily?.Handle;
        if (familyHandle is not null)
        {
            return string.Equals(familyHandle, FamilyHandle, StringComparison.Ordinal);
        }

        var productHandle = subscription.Product?.Handle;
        return productHandle is not null && catalogHandles is not null && catalogHandles.Contains(productHandle);
    }

    /// <summary>States that do not count as "the shopper holds this subscription". Undeclared states count as live (never create a second one on a maybe).</summary>
    private static bool IsLive(SubscriptionState? state) =>
        state is null
        || !(state == SubscriptionState.Canceled || state == SubscriptionState.Expired || state == SubscriptionState.FailedToCreate);

    // ---------------------------------------------------------------- catalog

    // ---------------------------------------------------------------- site facts

    private sealed record SiteFacts(bool? RelationshipInvoicingEnabled, string? Currency);

    /// <summary>
    /// The site's invoicing architecture and currency, read once per process. Only complete facts are cached, so a
    /// failed or partial read is retried on the next request.
    /// </summary>
    private async Task<SiteFacts> GetSiteFactsAsync(CancellationToken cancellationToken)
    {
        if (_siteFacts is { } cached)
        {
            return cached;
        }

        await _siteGate.WaitAsync(cancellationToken);
        try
        {
            if (_siteFacts is { } raced)
            {
                return raced;
            }

            var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
            var facts = new SiteFacts(response.Site.RelationshipInvoicingEnabled, response.Site.Currency);
            if (facts.RelationshipInvoicingEnabled is not null)
            {
                _siteFacts = facts;
            }

            return facts;
        }
        finally
        {
            _siteGate.Release();
        }
    }

    /// <summary>Plans still list when the site cannot be read; they just carry no currency code.</summary>
    private async Task<string?> TryGetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await GetSiteFactsAsync(cancellationToken)).Currency;
        }
        catch (Exception ex) when (ex is SdkException)
        {
            _logger.LogWarning(ex, "Reading the Maxio site failed; listing plans without a currency code.");
            return null;
        }
    }

    /// <summary>
    /// The invoice-style collection method this site's architecture accepts: Relationship Invoicing takes
    /// <c>remittance</c>, the legacy statements architecture takes <c>invoice</c>. Never guessed.
    /// </summary>
    private CollectionMethod InvoiceCollectionMethodFor(SiteFacts site) => site.RelationshipInvoicingEnabled switch
    {
        true => CollectionMethod.Remittance,
        false => CollectionMethod.Invoice,
        null => throw new BillingException(BillingFailureKind.Unavailable,
            "The billing site's invoicing setup could not be determined. Please retry."),
    };

    // ---------------------------------------------------------------- catalog

    private async Task<SubscriptionPlanCatalog> ReadCatalogAsync(string? currency, CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= CatalogMaxPages; page++)
        {
            var rows = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + FamilyHandle,
                    Page = page,
                    PerPage = CatalogPageSize,
                },
                cancellationToken: cancellationToken);

            foreach (var product in rows.Select(r => r.Product))
            {
                if (product?.Handle is null || product.ArchivedAt is not null || !seen.Add(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.ToString(),
                    currency));
            }

            if (rows.Count < CatalogPageSize)
            {
                return new SubscriptionPlanCatalog(plans, IsComplete: true);
            }
        }

        _logger.LogWarning("Product family {FamilyHandle} has more than {Cap} pages of products; the plan list is partial.", FamilyHandle, CatalogMaxPages);
        return new SubscriptionPlanCatalog(plans, IsComplete: false);
    }

    // ---------------------------------------------------------------- mapping & errors

    private static CustomerSubscription ToCustomerSubscription(Subscription s) => new(
        s.Id!.Value,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.Currency,
        s.State?.ToString(),
        s.CurrentPeriodEndsAt,
        s.NextAssessmentAt,
        s.CurrentPeriodStartedAt,
        s.CreatedAt);

    private CancellationTokenSource ReadBudget(CancellationToken callerToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(_settings.ReadBudget);
        return cts;
    }

    /// <summary>
    /// The one place SDK failures become <see cref="BillingException"/>. Returns null for the caller's own cancellation
    /// (and anything unexpected), which then propagates unchanged.
    /// </summary>
    private BillingException? Translate(Exception ex, string operation, CancellationToken callerToken)
    {
        switch (ex)
        {
            case BillingException billing:
                return billing;

            case ApiException<ListProductsForProductFamilyError> e:
                _logger.LogError("Maxio {Operation}: product family '{FamilyHandle}' returned HTTP {Status}.", operation, FamilyHandle, (int)e.StatusCode);
                return e.StatusCode == HttpStatusCode.NotFound
                    ? new BillingException(BillingFailureKind.Misconfigured, "Subscription plans are not available right now.", innerException: e)
                    : ByStatus(e, operation, Array.Empty<string>());

            case ApiException<CreateCustomerError> e:
                return e.Error.Match(
                    onCustomerErrorResponse1: body => ByStatus(e, operation, CustomerErrors(body)),
                    otherwise: _ => ByStatus(e, operation, Array.Empty<string>()));

            case ApiException<CreateSubscriptionError> e:
                return e.Error.Match(
                    onErrorListResponse1: body => ByStatus(e, operation, body.Errors),
                    otherwise: _ => ByStatus(e, operation, Array.Empty<string>()));

            case ApiException<RawError> e:
                if (e.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    // Maxio's 429 body carries a support reference; it holds no personal data.
                    var body = e.Error.ReadAsString();
                    _logger.LogWarning("Maxio {Operation} rate-limited: {Body}", operation, body.Length > 500 ? body[..500] : body);
                }

                return ByStatus(e, operation, Array.Empty<string>());

            case ResponseDeserializationException e:
                _logger.LogError(e, "Maxio {Operation} returned HTTP {Status} with a body that did not match {TargetType}.", operation, (int)e.StatusCode, e.TargetType);
                return (int)e.StatusCode is >= 200 and < 300
                    ? new BillingException(BillingFailureKind.InvalidResponse, "The billing system returned a response that could not be processed.", innerException: e)
                    : ByStatus(e, operation, Array.Empty<string>());

            case ApiException e:
                return ByStatus(e, operation, Array.Empty<string>());

            case SdkConnectionException e: // includes SdkTimeoutException
                _logger.LogWarning(e, "Maxio {Operation} failed: {Reason}.", operation, Describe(e));
                return new BillingException(BillingFailureKind.Unavailable, "The billing system could not be reached. Please retry.", innerException: e);

            case AuthSchemeException e:
                _logger.LogError(e, "Maxio credentials are not configured (Maxio:ApiKey).");
                return new BillingException(BillingFailureKind.Misconfigured, "Billing is not available right now.", innerException: e);

            case OperationCanceledException e when !callerToken.IsCancellationRequested:
                _logger.LogWarning("Maxio {Operation} exceeded its time budget.", operation);
                return new BillingException(BillingFailureKind.Unavailable, "The billing system did not answer in time. It is safe to retry.", innerException: e);

            default:
                return null;
        }
    }

    private BillingException ByStatus(ApiException e, string operation, IReadOnlyList<string> errors)
    {
        var status = (int)e.StatusCode;
        switch (status)
        {
            case 400 or 422:
                _logger.LogWarning("Maxio {Operation} rejected the request (HTTP {Status}): {Errors}", operation, status, string.Join(" | ", errors));
                return new BillingException(BillingFailureKind.Rejected,
                    "The billing system rejected the request.", errors, e);
            case 401 or 403:
                _logger.LogError("Maxio {Operation} refused our credentials (HTTP {Status}); check Maxio:ApiKey and Maxio:Subdomain.", operation, status);
                return new BillingException(BillingFailureKind.Misconfigured, "Billing is not available right now.", innerException: e);
            case 404:
                _logger.LogError("Maxio {Operation} returned 404; check Maxio:Subdomain / Maxio:BaseUrl.", operation);
                return new BillingException(BillingFailureKind.Misconfigured, "Billing is not available right now.", innerException: e);
            case 409 or 429 or >= 500:
                _logger.LogWarning("Maxio {Operation} is temporarily unavailable (HTTP {Status}).", operation, status);
                return new BillingException(BillingFailureKind.Unavailable, "The billing system is busy. Please retry.", innerException: e);
            default:
                _logger.LogError("Maxio {Operation} returned unexpected HTTP {Status}.", operation, status);
                return new BillingException(BillingFailureKind.InvalidResponse, "The billing system returned an unexpected response.", innerException: e);
        }
    }

    private static IReadOnlyList<string> CustomerErrors(CustomerErrorResponse1 body) =>
        body.Errors?.Match(
            onCustomerError: ce => ce.Customer is { } message ? new[] { message } : Array.Empty<string>(),
            onListOfString: list => list,
            otherwise: _ => Array.Empty<string>())
        ?? Array.Empty<string>();

    private static string Describe(Exception ex) => ex switch
    {
        SdkTimeoutException t => $"no answer within {t.Timeout.TotalSeconds:0}s",
        SdkConnectionException => "connection failed",
        ApiException a => $"HTTP {(int)a.StatusCode}",
        OperationCanceledException => "time budget exhausted",
        _ => ex.GetType().Name,
    };
}
