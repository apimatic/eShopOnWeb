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
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using M = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Subscription billing, with Maxio Advanced Billing as the system of record.</summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans offered: products of the configured Maxio product family.</summary>
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes <paramref name="user"/> to <paramref name="planHandle"/>. Idempotent per (user, plan):
    /// a repeat, a race or a retried dropped call returns the same subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingUser user, string planHandle, CancellationToken cancellationToken);

    /// <summary>The user's subscriptions. Never creates a Maxio customer.</summary>
    Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(BillingUser user, CancellationToken cancellationToken);
}

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    // Whole-call budgets. Each SDK attempt is separately bounded by options.Timeout (10 s, see
    // BillingServiceCollectionExtensions); these bound the sum, retries and backoff included.
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(45);

    private const int PlanPageSize = 200;      // Maxio's per_page maximum
    private const int MaxPlanPages = 10;       // hard stop that does not depend on the provider
    private const string PlanCacheKey = "maxio:plan-catalog";
    private static readonly TimeSpan PlanCacheTtl = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly Converge _converge;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    private readonly SemaphoreSlim _siteReadGate = new(1, 1);
    private volatile CollectionMethod? _invoiceCollectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        IOptions<MaxioSettings> settings,
        Converge converge,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _converge = converge;
        _cache = cache;
        _logger = logger;
    }

    private string FamilyHandle => _settings.ProductFamilyHandle!.Trim();

    // ------------------------------------------------------------------ public operations

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadBudget);
        return await Guard("list plans", () => GetCatalogAsync(forceRefresh: false, budget.Token), budget, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(BillingUser user, string planHandle, CancellationToken cancellationToken)
    {
        // The writes run on the budget alone: a caller that hangs up must not cut a write Maxio may already
        // be carrying out — its retry then finds the record. Reads before the first write also stop when
        // the caller goes away.
        using var budget = new CancellationTokenSource(SubscribeBudget);
        using var readBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);

        return await Guard("subscribe", async () =>
        {
            var plan = await ResolveOfferedPlanAsync(planHandle, readBudget.Token);
            if (plan.RequiresCreditCard == true)
            {
                // Card capture is not part of this integration: refuse before any write.
                throw new BillingException(422,
                    $"Plan '{plan.Handle}' requires a payment card, which this storefront does not collect. Choose a plan that does not require one.");
            }

            // Shoppers pay by invoice; the collection method must be one the site's architecture allows.
            var collectionMethod = await GetInvoiceCollectionMethodAsync(readBudget.Token);
            var customerReference = BillingReferences.CustomerReference(user.UserName);

            var customer = await EnsureCustomerAsync(user, customerReference, budget.Token);
            var converged = await EnsureSubscriptionAsync(customer, customerReference, plan, collectionMethod, budget.Token);

            _logger.LogInformation("Subscribe to plan {PlanHandle}: {Outcome} subscription {SubscriptionId} in state {State}.",
                plan.Handle, converged.Created ? "created" : "found existing", converged.Value.Id, converged.Value.State?.Value);

            return new SubscribeResult(ToSummary(converged.Value), converged.Created);
        }, budget, cancellationToken);
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(BillingUser user, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadBudget);

        return await Guard<IReadOnlyList<SubscriptionSummary>>("list my subscriptions", async () =>
        {
            var customerReference = BillingReferences.CustomerReference(user.UserName);
            var customer = await FindCustomerAsync(customerReference, budget.Token);
            if (customer is null)
            {
                return Array.Empty<SubscriptionSummary>();
            }

            var owned = await ListOwnedSubscriptionsAsync(customer, customerReference, budget.Token);
            return owned
                .OrderByDescending(s => s.CreatedAt)
                .Select(ToSummary)
                .ToList();
        }, budget, cancellationToken);
    }

    // ------------------------------------------------------------------ plans

    private async Task<PlanCatalog> GetCatalogAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && _cache.TryGetValue(PlanCacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var catalog = await FetchCatalogAsync(ct);
        _cache.Set(PlanCacheKey, catalog, PlanCacheTtl);
        return catalog;
    }

    private async Task<PlanCatalog> FetchCatalogAsync(CancellationToken ct)
    {
        var familyHandle = FamilyHandle;
        var plans = new List<SubscriptionPlan>();
        var complete = false;

        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var rows = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Page = page,
                    PerPage = PlanPageSize,
                },
                cancellationToken: ct);

            foreach (var row in rows)
            {
                var product = row?.Product;
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }

                if (product.ProductFamily?.Handle is { } productFamily
                    && !string.Equals(productFamily, familyHandle, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan
                {
                    Handle = product.Handle,
                    Name = product.Name ?? product.Handle,
                    Description = string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
                    PriceInCents = product.PriceInCents ?? 0,
                    Interval = product.Interval,
                    IntervalUnit = product.IntervalUnit?.Value,
                    RequiresCreditCard = product.RequireCreditCard,
                });
            }

            if (rows.Count < PlanPageSize)
            {
                complete = true;
                break;
            }
        }

        if (!complete)
        {
            _logger.LogWarning("Plan listing for the configured product family stopped at the {MaxPages}-page cap; the catalogue is marked truncated.", MaxPlanPages);
        }

        return new PlanCatalog(plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList(), Truncated: !complete);
    }

    /// <summary>
    /// Cross-operation invariant: the plan a caller subscribes to must be one this application offers —
    /// a product the configured family lists — not merely any product on the Maxio site.
    /// </summary>
    private async Task<SubscriptionPlan> ResolveOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        var catalog = await GetCatalogAsync(forceRefresh: false, ct);
        var plan = Find(catalog, planHandle);
        if (plan is null)
        {
            // The cache may predate a newly added plan: re-read once before refusing.
            catalog = await GetCatalogAsync(forceRefresh: true, ct);
            plan = Find(catalog, planHandle);
        }

        if (plan is not null)
        {
            return plan;
        }

        if (catalog.Truncated)
        {
            throw new BillingException(503, "The plan catalogue could not be read in full; please retry later.");
        }

        var available = string.Join(", ", catalog.Plans.Select(p => p.Handle));
        throw new BillingException(400, $"Unknown plan '{planHandle}'. Available plans: {available}.");

        static SubscriptionPlan? Find(PlanCatalog c, string handle) =>
            c.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ site architecture (step 0b)

    /// <summary>
    /// The collection method for invoice-paying shoppers that this Maxio site's architecture allows:
    /// remittance on Relationship Invoicing sites, invoice on statement-based sites. Read once and cached
    /// for the process lifetime — but only a successful read with a known flag is cached; a failure or an
    /// unknown flag is retried by the next subscribe.
    /// </summary>
    private async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        if (_invoiceCollectionMethod is { } known)
        {
            return known;
        }

        await _siteReadGate.WaitAsync(ct);
        try
        {
            if (_invoiceCollectionMethod is { } readMeanwhile)
            {
                return readMeanwhile;
            }

            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            var relationshipInvoicing = site.RelationshipInvoicingEnabled;
            if (relationshipInvoicing is null)
            {
                _logger.LogError("Maxio did not report the site's invoicing architecture; refusing to subscribe rather than guessing a collection method.");
                throw new BillingException(503, "Subscriptions are temporarily unavailable. Please retry later.");
            }

            var method = relationshipInvoicing.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            _logger.LogInformation("Maxio site {Subdomain} (test site: {IsTest}) uses {Architecture}; shoppers are subscribed with collection method {CollectionMethod}.",
                site.Subdomain, site.Test, relationshipInvoicing.Value ? "Relationship Invoicing" : "statement-based invoicing", method.Value);

            _invoiceCollectionMethod = method;
            return method;
        }
        finally
        {
            _siteReadGate.Release();
        }
    }

    // ------------------------------------------------------------------ customer (REPEATS row C)

    private async Task<M.Customer> EnsureCustomerAsync(BillingUser user, string customerReference, CancellationToken ct)
    {
        var converged = await _converge.Once(
            "customer:" + customerReference,
            find: t => FindCustomerAsync(customerReference, t),
            write: t => CreateCustomerAsync(user, customerReference, t),
            ct);

        if (converged.Created)
        {
            _logger.LogInformation("Created Maxio customer {CustomerId} for the caller.", converged.Value.Id);
        }

        return converged.Value;
    }

    /// <summary>Find by reference. Null only on a definite miss (404), never on an unreadable answer.</summary>
    private async Task<M.Customer?> FindCustomerAsync(string customerReference, CancellationToken ct)
    {
        M.CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = customerReference },
                cancellationToken: ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var customer = response.Customer;
        if (customer?.Id is null || !string.Equals(customer.Reference, customerReference, StringComparison.Ordinal))
        {
            _logger.LogWarning("Maxio customer lookup by reference returned a record that does not carry the requested reference; treating it as not found.");
            return null;
        }

        return customer;
    }

    private async Task<M.Customer> CreateCustomerAsync(BillingUser user, string customerReference, CancellationToken ct)
    {
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : email;

        var response = await _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new M.CreateCustomerRequest
                {
                    Customer = new M.CreateCustomer
                    {
                        FirstName = firstName,
                        LastName = "eShopOnWeb",
                        Email = email,
                        Reference = customerReference,
                    },
                },
            },
            cancellationToken: ct);

        var customer = response.Customer;
        if (customer?.Id is null || !string.Equals(customer.Reference, customerReference, StringComparison.Ordinal))
        {
            throw new UnconfirmedWriteException("Maxio accepted the customer but did not return it with the requested reference.");
        }

        return customer;
    }

    // ------------------------------------------------------------------ subscription (REPEATS row S)

    private async Task<Converged<M.Subscription>> EnsureSubscriptionAsync(
        M.Customer customer, string customerReference, SubscriptionPlan plan, CollectionMethod collectionMethod, CancellationToken ct)
    {
        // What the latest find saw; the write derives the subscription reference from it.
        IReadOnlyList<M.Subscription> owned = Array.Empty<M.Subscription>();

        return await _converge.Once(
            $"subscription:{customerReference}:{plan.Handle}",
            find: async t =>
            {
                owned = await ListOwnedSubscriptionsAsync(customer, customerReference, t);
                return PickLiveSubscription(owned, plan.Handle, customerReference);
            },
            write: async t =>
            {
                var reference = BillingReferences.SubscriptionReference(customerReference, plan.Handle,
                    priorEnded: owned.Count(s => HasPlan(s, plan.Handle) && IsEnded(s)));

                var response = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new M.CreateSubscriptionRequest
                        {
                            Subscription = new M.CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customer.Id,
                                Reference = reference,
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    },
                    cancellationToken: t);

                var created = response.Subscription;
                if (created?.Id is null)
                {
                    throw new UnconfirmedWriteException("Maxio accepted the subscription but returned no subscription record.");
                }

                return created;
            },
            ct);
    }

    /// <summary>The customer's subscriptions, minus any row that names a different customer.</summary>
    private async Task<IReadOnlyList<M.Subscription>> ListOwnedSubscriptionsAsync(
        M.Customer customer, string customerReference, CancellationToken ct)
    {
        var rows = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value },
            cancellationToken: ct);

        var owned = new List<M.Subscription>(rows.Count);
        foreach (var row in rows)
        {
            var subscription = row?.Subscription;
            if (subscription is null)
            {
                continue;
            }

            if (subscription.Customer?.Reference is { } owner && !string.Equals(owner, customerReference, StringComparison.Ordinal))
            {
                _logger.LogWarning("Dropped subscription {SubscriptionId} from a customer listing: it names a different customer.", subscription.Id);
                continue;
            }

            owned.Add(subscription);
        }

        return owned;
    }

    /// <summary>
    /// The subscription that settles (user, plan): a non-ended subscription to that plan. Preference: one
    /// carrying our reference, then the most recently created.
    /// </summary>
    private M.Subscription? PickLiveSubscription(IReadOnlyList<M.Subscription> owned, string planHandle, string customerReference)
    {
        var referencePrefix = BillingReferences.SubscriptionReference(customerReference, planHandle, priorEnded: 0);
        var live = owned
            .Where(s => HasPlan(s, planHandle) && !IsEnded(s))
            .OrderByDescending(s => s.Reference is { } r && r.StartsWith(referencePrefix, StringComparison.Ordinal))
            .ThenByDescending(s => s.CreatedAt)
            .ToList();

        if (live.Count > 1)
        {
            _logger.LogWarning("Found {Count} live subscriptions to plan {PlanHandle} for one customer; answering with the preferred one.", live.Count, planHandle);
        }

        return live.FirstOrDefault();
    }

    private static bool HasPlan(M.Subscription s, string planHandle) =>
        string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal);

    /// <summary>States after which the subscription no longer stands for the user's intent to subscribe.</summary>
    private static bool IsEnded(M.Subscription s) =>
        s.State is { } state
        && (state == SubscriptionState.Canceled || state == SubscriptionState.Expired || state == SubscriptionState.FailedToCreate);

    private static SubscriptionSummary ToSummary(M.Subscription s) => new()
    {
        SubscriptionId = s.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        State = s.State?.Value,
        PriceInCents = s.ProductPriceInCents,
        BalanceInCents = s.BalanceInCents,
        Currency = s.Currency,
        PaymentCollectionMethod = s.PaymentCollectionMethod?.Value,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        NextBillingAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        ActivatedAt = s.ActivatedAt,
        CreatedAt = s.CreatedAt,
    };

    // ------------------------------------------------------------------ the one error boundary

    /// <summary>
    /// Runs <paramref name="call"/> and converts every SDK failure into a <see cref="BillingException"/>
    /// with a caller-safe message and a status that keeps distinct failures distinct.
    /// </summary>
    private async Task<T> Guard<T>(string operation, Func<Task<T>> call, CancellationTokenSource budget, CancellationToken callerToken)
    {
        try
        {
            return await call();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            throw ex.Error.Match(
                onString: _ =>
                {
                    _logger.LogError("Maxio has no product family with the configured handle (check Maxio:ProductFamilyHandle) during {Operation}.", operation);
                    return new BillingException(503, "The subscription plan catalogue is not available.", inner: ex);
                },
                otherwise: raw => FromStatus(operation, ex.StatusCode, Array.Empty<string>(), ex));
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var errors = ex.Error.Match(
                onCustomerErrorResponse1: body => ErrorsOf(body),
                otherwise: _ => Array.Empty<string>());
            throw FromStatus(operation, ex.StatusCode, errors, ex);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            var errors = ex.Error.Match(
                onErrorListResponse1: body => body.Errors,
                otherwise: _ => Array.Empty<string>());
            throw FromStatus(operation, ex.StatusCode, errors, ex);
        }
        catch (ApiException<RawError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                // Maxio's 429 body carries its support reference.
                _logger.LogWarning("Maxio rate limit hit during {Operation}: {Body}", operation, Truncate(ex.Error.ReadAsString()));
            }
            throw FromStatus(operation, ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError("Maxio returned an unreadable {Status} body for {Operation} (expected {TargetType}).", (int)ex.StatusCode, operation, ex.TargetType.Name);
            var status = (int)ex.StatusCode is >= 400 and < 500 and not 401 and not 403 and not 429 ? 422 : 502;
            throw new BillingException(status, "The billing provider returned a response that could not be processed. The request is safe to retry.", inner: ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("Maxio did not answer within {Timeout} during {Operation}.", ex.Timeout, operation);
            throw new BillingException(504, "The billing provider did not answer in time. The request is safe to retry.", inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex.InnerException, "Maxio was unreachable during {Operation}.", operation);
            throw new BillingException(503, "The billing provider is unreachable. The request is safe to retry.", inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogCritical("Maxio credentials are not configured for {Operation}.", operation);
            throw new BillingException(502, "The billing provider is unavailable.", inner: ex);
        }
        catch (UnconfirmedWriteException ex)
        {
            _logger.LogError("{Operation}: {Reason}", operation, ex.Message);
            throw new BillingException(502, "The billing provider's answer could not be confirmed. The request is safe to retry.", inner: ex);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            _logger.LogError("{Operation} exceeded its time budget.", operation);
            throw new BillingException(504, "The billing operation did not complete in time; its outcome is unknown. The request is safe to retry.", inner: ex);
        }
    }

    private BillingException FromStatus(string operation, HttpStatusCode status, IReadOnlyList<string> errors, Exception inner)
    {
        var code = (int)status;
        switch (code)
        {
            case 401 or 403:
                _logger.LogCritical("Maxio rejected this application's credentials ({Status}) during {Operation}. Check Maxio:ApiKey / Maxio:Subdomain.", code, operation);
                return new BillingException(502, "The billing provider is unavailable.", inner: inner);
            case 429:
                return new BillingException(503, "The billing provider is busy. Please retry shortly.", inner: inner);
            case 422:
                _logger.LogWarning("Maxio rejected {Operation} ({Status}): {Errors}", operation, code, string.Join(" | ", errors));
                return new BillingException(422, "The billing provider rejected the request.", errors, inner);
            default:
                _logger.LogError("Maxio answered {Status} during {Operation}.", code, operation);
                return new BillingException(502, "The billing provider could not complete the request. The request is safe to retry.", inner: inner);
        }
    }

    private static IReadOnlyList<string> ErrorsOf(M.CustomerErrorResponse1 body) =>
        body.Errors is null
            ? Array.Empty<string>()
            : body.Errors.Match(
                onCustomerError: e => e.Customer is { } message ? new[] { message } : Array.Empty<string>(),
                onListOfString: list => list,
                otherwise: raw => new[] { raw.ToString() });

    private static string Truncate(string text) => text.Length <= 500 ? text : text[..500];
}

/// <summary>
/// Deterministic Maxio references derived from what a request is for, so repeats converge on one record.
/// </summary>
public static class BillingReferences
{
    /// <summary>
    /// The customer reference for an eShopOnWeb user: a fixed prefix plus a hash of the normalised user
    /// name. Stable across restarts (unlike the in-memory Identity id), unique per user, and not raw PII.
    /// </summary>
    public static string CustomerReference(string userName)
    {
        var normalised = userName.Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalised));
        return "eshop-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>
    /// The subscription reference for (user, plan). After <paramref name="priorEnded"/> ended
    /// subscriptions to the same plan, the next one carries a generation suffix so a re-subscribe never
    /// collides with the reference of a canceled subscription.
    /// </summary>
    public static string SubscriptionReference(string customerReference, string planHandle, int priorEnded)
    {
        var baseReference = $"{customerReference}-{planHandle}";
        return priorEnded == 0 ? baseReference : $"{baseReference}-{priorEnded + 1}";
    }
}
