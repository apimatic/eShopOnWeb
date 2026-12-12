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
/// <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing — the only class that calls the SDK.
/// Every call runs inside a time budget; every SDK failure is translated to a <see cref="BillingException"/>
/// here, so no SDK type leaves this class.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>Maxio's maximum page size for product lists.</summary>
    internal const int ProductPageSize = 200;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    // Site architecture → collection method; benign race (idempotent read), refreshed hourly.
    private volatile CachedCollectionMethod? _collectionMethod;

    private sealed record CachedCollectionMethod(CollectionMethod Method, DateTimeOffset ExpiresAt);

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

    private TimeSpan ReadBudget => TimeSpan.FromSeconds(_settings.ReadBudgetSeconds);
    private TimeSpan WriteBudget => TimeSpan.FromSeconds(_settings.WriteBudgetSeconds);

    // ------------------------------------------------------------------ public surface

    public Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default) =>
        Guard("list plans", () => ReadCatalogAsync(cancellationToken));

    public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default) =>
        Guard("subscribe", async () =>
        {
            ArgumentNullException.ThrowIfNull(subscriber);
            var handle = planHandle?.Trim() ?? string.Empty;
            if (handle.Length == 0)
            {
                throw new UnknownSubscriptionPlanException(handle);
            }

            // Cross-operation invariant: only a plan the configured family offers can be subscribed to.
            await EnsurePlanIsOfferedAsync(handle, cancellationToken);

            var collectionMethod = await ResolveCollectionMethodAsync(cancellationToken);
            var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
            var customerId = customer.Id!.Value;

            var subscriptionReference = SubscriptionReference(subscriber.UserName, handle);
            var created = false;
            var subscription = await _converge.Once(
                $"subscription|{subscriptionReference}",
                ct => FindSubscriptionAsync(subscriptionReference, ct),
                async () =>
                {
                    var result = await CreateSubscriptionAsync(customerId, handle, subscriptionReference, collectionMethod);
                    created = true;
                    return result;
                },
                cancellationToken);

            _logger.LogInformation(
                "Subscription {SubscriptionId} for plan {PlanHandle} {Outcome} (reference {SubscriptionReference}).",
                subscription.Id, handle, created ? "created" : "already existed", subscriptionReference);

            return new SubscribeResult(ToBillingSubscription(subscription), created);
        });

    public Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default) =>
        Guard("list my subscriptions", async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(userName);
            var customer = await FindCustomerAsync(CustomerReference(userName), cancellationToken);
            if (customer?.Id is not int customerId)
            {
                // No billing customer yet: the shopper has never subscribed. Reads never create one.
                return (IReadOnlyList<BillingSubscription>)Array.Empty<BillingSubscription>();
            }

            var items = await Read(
                ct => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: ct),
                cancellationToken);

            return items
                .Select(item => item.Subscription)
                .Where(s => s?.Id is not null)
                .Select(s => ToBillingSubscription(s!))
                .OrderByDescending(s => s.CreatedAt)
                .ToList();
        });

    // ------------------------------------------------------------------ keys

    /// <summary>
    /// The Maxio customer reference standing for an eShopOnWeb user. Derived from the user name carried by
    /// the API token (Identity user names are unique and case-insensitive); the Identity row id is not used
    /// because it is not stable across in-memory re-seeds. ':' is not a legal Identity user-name character,
    /// so the prefix cannot collide with a user name.
    /// </summary>
    internal static string CustomerReference(string userName) =>
        "eshop:" + userName.Trim().ToLowerInvariant();

    /// <summary>The subscription reference for (user, plan) — one subscription per shopper and plan.</summary>
    internal static string SubscriptionReference(string userName, string planHandle) =>
        CustomerReference(userName) + ":" + planHandle;

    // ------------------------------------------------------------------ plans

    private async Task<SubscriptionPlanCatalog> ReadCatalogAsync(CancellationToken cancellationToken)
    {
        var familyId = "handle:" + _settings.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlan>();
        var seenProductIds = new HashSet<int>();

        for (var page = 1; page <= _settings.PlanCatalogMaxPages; page++)
        {
            var currentPage = page;
            var products = await Read(
                ct => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = currentPage,
                        PerPage = ProductPageSize,
                    },
                    cancellationToken: ct),
                cancellationToken);

            var newOnPage = 0;
            foreach (var product in products.Select(p => p.Product))
            {
                if (product.Id is int id && !seenProductIds.Add(id))
                {
                    continue;
                }

                newOnPage++;
                if (product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue; // archived, or not addressable by handle — not offered
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    CentsToAmount(product.PriceInCents),
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (products.Count < ProductPageSize)
            {
                return new SubscriptionPlanCatalog(Sorted(plans), Truncated: false);
            }

            if (newOnPage == 0)
            {
                break; // a full page with nothing new: the provider is not advancing — stop, report as partial
            }
        }

        _logger.LogWarning(
            "Plan catalog for product family {ProductFamilyHandle} was cut short after {MaxPages} pages; result is partial.",
            _settings.ProductFamilyHandle, _settings.PlanCatalogMaxPages);
        return new SubscriptionPlanCatalog(Sorted(plans), Truncated: true);

        static IReadOnlyList<SubscriptionPlan> Sorted(List<SubscriptionPlan> list) =>
            list.OrderBy(p => p.Price ?? decimal.MaxValue).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    private async Task EnsurePlanIsOfferedAsync(string handle, CancellationToken cancellationToken)
    {
        var catalog = await ReadCatalogAsync(cancellationToken);
        if (catalog.Plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
        {
            return;
        }

        if (catalog.Truncated)
        {
            // Not in the part we could read — we cannot say the plan does not exist.
            throw new BillingProviderException(BillingFailureKind.Unavailable,
                "The plan catalog could not be read completely; please try again later.");
        }

        throw new UnknownSubscriptionPlanException(handle);
    }

    // ------------------------------------------------------------------ customers

    private async Task<Customer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber.UserName);
        var created = false;
        var customer = await _converge.Once(
            $"customer|{reference}",
            ct => FindCustomerAsync(reference, ct),
            async () =>
            {
                var (firstName, lastName) = NamesFor(subscriber);
                var response = await Write(ct => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = firstName,
                                LastName = lastName,
                                Email = subscriber.Email,
                                Reference = reference,
                            },
                        },
                    },
                    // POST: the SDK only resends it on 408/425/429/503; a resend is refused by the
                    // unique reference and converges through the re-find.
                    cancellationToken: ct));
                created = true;
                return response.Customer;
            },
            cancellationToken);

        if (customer.Id is null)
        {
            throw new MaxioOutcomeUnknownException("The billing customer record carries no id.");
        }

        if (created)
        {
            _logger.LogInformation("Created billing customer {CustomerId} (reference {CustomerReference}).", customer.Id, reference);
        }

        return customer;
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        CustomerResponse response;
        try
        {
            response = await Read(
                ct => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: ct),
                cancellationToken);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var customer = response.Customer;
        if (!string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase))
        {
            // Never adopt a record that does not carry the key we asked for.
            throw new BillingProviderException(BillingFailureKind.Misconfigured,
                "The billing provider returned an unexpected customer record.");
        }

        return customer;
    }

    private static (string FirstName, string LastName) NamesFor(Subscriber subscriber)
    {
        // eShopOnWeb users carry no personal names; derive presentable ones from the e-mail local part.
        var source = string.IsNullOrWhiteSpace(subscriber.Email) ? subscriber.UserName : subscriber.Email;
        var local = source.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? Capitalize(parts[0]) : "eShop";
        var last = parts.Length > 1 ? string.Join(" ", parts.Skip(1).Select(Capitalize)) : "Shopper";
        return (first, last);

        static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        SubscriptionResponse response;
        try
        {
            response = await Read(
                ct => _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: ct),
                cancellationToken);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null; // 404: no subscription holds this reference
        }

        var subscription = response.Subscription;
        if (subscription is null)
        {
            return null;
        }

        if (!string.Equals(subscription.Reference, reference, StringComparison.OrdinalIgnoreCase) || subscription.Id is null)
        {
            throw new BillingProviderException(BillingFailureKind.Misconfigured,
                "The billing provider returned an unexpected subscription record.");
        }

        return subscription;
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CollectionMethod collectionMethod)
    {
        var response = await Write(ct => _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        Reference = reference,
                        // eShopOnWeb captures no card: the shopper pays the invoices Maxio issues instead of
                        // being charged automatically (rules createSubscription.19 / .40).
                        PaymentCollectionMethod = collectionMethod,
                    },
                },
            },
            // Provider-side uniqueness of a subscription reference is not documented, so the SDK must never
            // resend this POST on its own; Converge owns the retry (find-before-write, re-find on failure).
            requestOptions: new RequestOptions { MaxRetries = 0 },
            cancellationToken: ct));

        return response.Subscription is { Id: not null } subscription
            ? subscription
            : throw new MaxioOutcomeUnknownException("The subscription was accepted but the response carried no subscription.");
    }

    /// <summary>
    /// The invoice-based collection method valid for the site's architecture (rules createSubscription.1 / .6):
    /// <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on legacy statement-based sites.
    /// The architecture is read from the site once and cached for an hour.
    /// </summary>
    private async Task<CollectionMethod> ResolveCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_collectionMethod is { } cached && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.Method;
        }

        var siteResponse = await Read(ct => _client.Sites.ReadSite(cancellationToken: ct), cancellationToken);
        var relationshipInvoicing = siteResponse.Site.RelationshipInvoicingEnabled;
        if (relationshipInvoicing is null)
        {
            _logger.LogWarning("Maxio site did not report its invoicing architecture; assuming Relationship Invoicing.");
        }

        var method = relationshipInvoicing == false ? CollectionMethod.Invoice : CollectionMethod.Remittance;
        _collectionMethod = new CachedCollectionMethod(method, DateTimeOffset.UtcNow.AddHours(1));
        return method;
    }

    // ------------------------------------------------------------------ mapping

    private static BillingSubscription ToBillingSubscription(Subscription s) => new(
        s.Id!.Value,
        s.Product?.Handle,
        s.Product?.Name,
        CentsToAmount(s.ProductPriceInCents ?? s.Product?.PriceInCents),
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit?.Value,
        s.State?.Value ?? "unknown",
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CurrentPeriodEndsAt,
        s.ActivatedAt,
        s.CreatedAt);

    private static decimal? CentsToAmount(long? cents) => cents is long c ? c / 100m : null;

    // ------------------------------------------------------------------ call budgets

    /// <summary>A read: bounded by the read budget and cancelled if the caller goes away.</summary>
    private async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new MaxioOutcomeUnknownException($"The billing provider did not answer within {ReadBudget.TotalSeconds:0}s.");
        }
    }

    /// <summary>
    /// A write: bounded by the write budget only — never by the caller's abort, so a shopper closing the tab
    /// cannot cut a write the provider may already be carrying out.
    /// </summary>
    private async Task<T> Write<T>(Func<CancellationToken, Task<T>> call)
    {
        using var budget = new CancellationTokenSource(WriteBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            throw new MaxioOutcomeUnknownException($"The billing provider did not confirm the write within {WriteBudget.TotalSeconds:0}s.");
        }
    }

    // ------------------------------------------------------------------ error boundary

    /// <summary>
    /// The single place SDK failures become <see cref="BillingException"/>s. Typed (Case A) bodies are read
    /// here, inside the per-operation catch, where their concrete type is known.
    /// </summary>
    private async Task<T> Guard<T>(string operation, Func<Task<T>> body)
    {
        try
        {
            return await body();
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            throw Log(operation, ex, ex.Error.Match(
                onString: _ => new BillingProviderException(BillingFailureKind.Misconfigured,
                    "The configured subscription product family was not found.", ex.StatusCode, ex),
                otherwise: raw => FromStatus(ex, raw.ReadAsString())));
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw Log(operation, ex, ex.Error.Match(
                onCustomerErrorResponse1: body => FromStatus(ex, Describe(body.Errors)),
                otherwise: raw => FromStatus(ex, raw.ReadAsString())));
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Log(operation, ex, ex.Error.Match(
                onErrorListResponse1: body => FromStatus(ex, string.Join(" ", body.Errors)),
                otherwise: raw => FromStatus(ex, raw.ReadAsString())));
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw Log(operation, ex, ex.Error.Match(
                onNoContent: raw => FromStatus(ex, raw.ReadAsString()),
                otherwise: raw => FromStatus(ex, raw.ReadAsString())));
        }
        catch (ApiException<RawError> ex)
        {
            throw Log(operation, ex, FromStatus(ex, ex.Error.ReadAsString()));
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded but its answer is unreadable. Non-2xx: refused, detail lost.
            var translated = (int)ex.StatusCode is >= 200 and < 300
                ? new BillingProviderException(BillingFailureKind.Misconfigured,
                    "The billing provider returned a response that could not be processed.", ex.StatusCode, ex)
                : FromStatus(ex, detail: null);
            throw Log(operation, ex, translated);
        }
        catch (MaxioOutcomeUnknownException ex)
        {
            var kind = operation == "subscribe" ? BillingFailureKind.OutcomeUnknown : BillingFailureKind.Unavailable;
            throw Log(operation, ex, new BillingProviderException(kind,
                kind == BillingFailureKind.OutcomeUnknown
                    ? "The billing provider could not confirm the subscription. Repeating the same request is safe."
                    : "The billing provider did not answer in time; please try again.",
                innerException: ex));
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            throw Log(operation, ex, new BillingProviderException(BillingFailureKind.Unavailable,
                "The billing provider is unreachable; please try again.", innerException: ex));
        }
        catch (AuthSchemeException ex)
        {
            throw Log(operation, ex, new BillingProviderException(BillingFailureKind.Misconfigured,
                "Billing is not configured correctly.", innerException: ex));
        }
    }

    private static BillingProviderException FromStatus(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        return status switch
        {
            // Our credentials, our quota — never the caller's fault.
            401 or 403 => new BillingProviderException(BillingFailureKind.Misconfigured,
                "The billing provider refused our credentials.", ex.StatusCode, ex),
            404 => new BillingProviderException(BillingFailureKind.Misconfigured,
                "A billing resource the integration relies on was not found.", ex.StatusCode, ex),
            408 or 429 => new BillingProviderException(BillingFailureKind.Unavailable,
                "The billing provider is busy; please try again shortly.", ex.StatusCode, ex),
            >= 400 and < 500 => new BillingProviderException(BillingFailureKind.Rejected,
                string.IsNullOrWhiteSpace(detail) || detail.TrimStart().StartsWith('<')
                    ? "The billing provider rejected the request."
                    : $"The billing provider rejected the request: {Truncate(detail.Trim(), 500)}",
                ex.StatusCode, ex),
            _ => new BillingProviderException(BillingFailureKind.Unavailable,
                "The billing provider is unavailable; please try again.", ex.StatusCode, ex),
        };
    }

    private static string? Describe(MaxioAdvancedBilling.Models.AnyOf.Errors1? errors) =>
        errors?.Match(
            onCustomerError: e => e.Customer,
            onListOfString: list => string.Join(" ", list),
            otherwise: raw => raw.ToString());

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private BillingProviderException Log(string operation, Exception cause, BillingProviderException translated)
    {
        // Logs what support needs (operation, provider status, the provider's error text) — never request bodies.
        _logger.LogWarning(cause,
            "Maxio {Operation} failed: {FailureKind} (provider status {ProviderStatus}). {Detail}",
            operation, translated.Kind, translated.ProviderStatus is { } s ? (int)s : null, translated.Message);
        return translated;
    }
}
