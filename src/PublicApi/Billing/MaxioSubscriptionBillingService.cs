using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that fronts the Maxio SDK: call budgets, the error-translation ladder and
/// repeat/race/dropped-call convergence all live here.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int ProductsPageSize = 200; // provider maximum per page

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly SemaphoreSlim _siteGate = new(1, 1);
    private CollectionMethod? _noCardCollectionMethod; // cached per process once read successfully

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

    // ---------------------------------------------------------------- plans

    public async Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        var familyId = "handle:" + _settings.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlan>();
        var complete = false;

        for (var page = 1; page <= _settings.MaxPlanPages; page++)
        {
            var currentPage = page;
            var items = await Read("ListProductsForProductFamily", ct => _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = familyId,
                    Page = currentPage,
                    PerPage = ProductsPageSize,
                },
                cancellationToken: ct), cancellationToken);

            foreach (var product in items.Select(item => item?.Product))
            {
                if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Id,
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit?.Value));
            }

            if (items.Count < ProductsPageSize)
            {
                complete = true; // a short (or empty) page is the provider's last page
                break;
            }
        }

        if (!complete)
        {
            _logger.LogWarning("Plan listing stopped at the page cap ({MaxPages} pages); the catalog is truncated.", _settings.MaxPlanPages);
        }

        return new SubscriptionPlanCatalog(plans, Truncated: !complete);
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken)
    {
        // Cross-operation invariant: the plan must be one the configured family offers right now.
        var catalog = await ListPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            if (catalog.Truncated)
            {
                throw new BillingUnavailableException("ListProductsForProductFamily",
                    "The plan catalog could not be read completely, so the plan could not be confirmed.", null, null, retryable: false);
            }

            throw new PlanNotOfferedException(planHandle);
        }

        // Signup happens without card capture, so the subscription is billed by invoice (createSubscription.19 / .6).
        var collectionMethod = await NoCardCollectionMethod(cancellationToken);

        // Parent first: one Maxio customer per eShop user, keyed by the customer reference.
        var customerResult = await _converge.Once(
            key: "customer:" + customer.Reference,
            find: ct => FindCustomer(customer.Reference, ct),
            write: () => CreateCustomer(customer),
            settleAfterFailure: SettleAfterWriteFailure,
            onReFindFailed: (write, refind) => new BillingOutcomeUnknownException("CreateCustomer", write, refind),
            waitToken: cancellationToken);
        var customerId = customerResult.Value.Id!.Value;
        _logger.LogInformation("Billing customer {CustomerId} {Outcome}.", customerId, customerResult.Outcome);

        // One subscription per (user, plan), keyed by the subscription reference.
        var subscriptionReference = SubscriptionReference(customer.Reference, plan.Handle);
        var subscriptionResult = await _converge.Once(
            key: "subscription:" + subscriptionReference,
            find: ct => FindSubscription(subscriptionReference, customerId, ct),
            write: () => CreateSubscription(subscriptionReference, customerId, plan.Handle, collectionMethod),
            settleAfterFailure: SettleAfterWriteFailure,
            onReFindFailed: (write, refind) => new BillingOutcomeUnknownException("CreateSubscription", write, refind),
            waitToken: cancellationToken);
        _logger.LogInformation("Subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle} {Outcome}.",
            subscriptionResult.Value.Id, customerId, plan.Handle, subscriptionResult.Outcome);

        return new SubscribeResult(ToDetails(subscriptionResult.Value), subscriptionResult.Created);
    }

    /// <summary>The subscription's idempotency key at the provider: who + what they asked for.</summary>
    public static string SubscriptionReference(string customerReference, string planHandle) =>
        $"{customerReference}:{planHandle.ToLowerInvariant()}";

    // Every write failure may have left a record behind (dropped connection, timeout, unreadable 2xx,
    // a duplicate-reference refusal from a racing instance): settle it by looking again.
    private static bool SettleAfterWriteFailure(Exception failure) => failure is not OperationCanceledException;

    // ---------------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string customerReference, CancellationToken cancellationToken)
    {
        var customer = await FindCustomer(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await Read("ListCustomerSubscriptions", ct => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value },
            cancellationToken: ct), cancellationToken);

        return subscriptions
            .Select(item => item?.Subscription)
            .Where(s => s?.Id is not null)
            .Select(s => ToDetails(s!))
            .OrderByDescending(s => s.ActivatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    // ---------------------------------------------------------------- provider calls

    private Task<Customer?> FindCustomer(string reference, CancellationToken cancellationToken) =>
        Read("ReadCustomerByReference", async ct =>
        {
            CustomerResponse response;
            try
            {
                response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference },
                    cancellationToken: ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null; // no customer holds this reference
            }

            var found = response.Customer;
            if (found?.Id is null)
            {
                throw new BillingUnavailableException("ReadCustomerByReference",
                    "The billing system returned a customer without an id.", HttpStatusCode.OK, null, retryable: false);
            }

            if (!string.Equals(found.Reference, reference, StringComparison.OrdinalIgnoreCase))
            {
                throw new BillingConflictException("The billing customer found for this account does not carry its reference.");
            }

            return found;
        }, cancellationToken);

    private Task<Customer> CreateCustomer(BillingCustomer customer) =>
        Write("CreateCustomer", async ct =>
        {
            var response = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = customer.FirstName,
                            LastName = customer.LastName,
                            Email = customer.Email,
                            Reference = customer.Reference,
                        },
                    },
                },
                cancellationToken: ct);

            if (response.Customer?.Id is null)
            {
                // The write happened but its result is unusable: let Converge re-find by reference.
                throw new BillingUnavailableException("CreateCustomer",
                    "The billing system returned a customer without an id.", HttpStatusCode.OK, null);
            }

            return response.Customer;
        });

    private Task<Subscription?> FindSubscription(string reference, int customerId, CancellationToken cancellationToken) =>
        Read("FindSubscription", async ct =>
        {
            SubscriptionResponse response;
            try
            {
                response = await _client.Subscriptions.FindSubscription(
                    new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: ct);
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
            {
                return null; // no subscription holds this reference
            }

            var found = response.Subscription;
            if (found?.Id is null || !string.Equals(found.Reference, reference, StringComparison.OrdinalIgnoreCase))
            {
                return null; // a match must carry the key we sent
            }

            if (found.Customer?.Id is { } ownerId && ownerId != customerId)
            {
                throw new BillingConflictException("A subscription with this account's reference belongs to a different billing customer.");
            }

            return found;
        }, cancellationToken);

    /// <summary>
    /// The invoice-based collection method this site accepts: <c>remittance</c> on Relationship Invoicing sites,
    /// <c>invoice</c> on statement-based sites (createSubscription.6). Automatic collection would require a payment
    /// method at signup for a paid plan (createSubscription.19), which this flow does not capture.
    /// </summary>
    private async Task<CollectionMethod> NoCardCollectionMethod(CancellationToken cancellationToken)
    {
        if (_noCardCollectionMethod is { } cached)
        {
            return cached;
        }

        await _siteGate.WaitAsync(cancellationToken);
        try
        {
            if (_noCardCollectionMethod is { } raced)
            {
                return raced;
            }

            var site = (await Read("ReadSite", ct => _client.Sites.ReadSite(cancellationToken: ct), cancellationToken)).Site;
            CollectionMethod method = site.RelationshipInvoicingEnabled switch
            {
                true => CollectionMethod.Remittance,
                false => CollectionMethod.Invoice,
                null => CollectionMethod.TryGetKnownValue(site.DefaultPaymentCollectionMethod, out var siteDefault)
                        && (siteDefault == CollectionMethod.Remittance || siteDefault == CollectionMethod.Invoice)
                    ? siteDefault!
                    : CollectionMethod.Invoice,
            };

            _logger.LogInformation("Maxio site uses relationship invoicing: {RelationshipInvoicing}; subscriptions are collected by {CollectionMethod}.",
                site.RelationshipInvoicingEnabled, method.Value);
            _noCardCollectionMethod = method;
            return method;
        }
        finally
        {
            _siteGate.Release();
        }
    }

    private Task<Subscription> CreateSubscription(string reference, int customerId, string productHandle, CollectionMethod collectionMethod) =>
        Write("CreateSubscription", async ct =>
        {
            var response = await _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = productHandle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = collectionMethod,
                        },
                    },
                },
                cancellationToken: ct);

            if (response.Subscription?.Id is not null)
            {
                return response.Subscription;
            }

            // Created, but the body carried no subscription: read it back by its reference.
            return await FindSubscription(reference, customerId, ct)
                ?? throw new BillingUnavailableException("CreateSubscription",
                    "The billing system did not return the new subscription.", HttpStatusCode.OK, null);
        });

    // ---------------------------------------------------------------- budgets + error ladder

    /// <summary>A read: bounded by the read budget AND the caller's token (a hang-up stops it).</summary>
    private async Task<T> Read<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken callerToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(ReadBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException(operation, "The billing system did not answer in time.", null, ex);
        }
        catch (Exception ex) when (Translate(operation, ex) is { } translated)
        {
            throw translated;
        }
    }

    /// <summary>A write: bounded by the write budget only — a caller hanging up must not cut a write the provider may be carrying out.</summary>
    private async Task<T> Write<T>(string operation, Func<CancellationToken, Task<T>> call)
    {
        using var budget = new CancellationTokenSource(WriteBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (OperationCanceledException ex)
        {
            throw new BillingUnavailableException(operation, "The billing system did not answer in time.", null, ex);
        }
        catch (Exception ex) when (Translate(operation, ex) is { } translated)
        {
            throw translated;
        }
    }

    /// <summary>The single SDK-failure → billing-failure ladder. Returns null for anything that is not an SDK failure.</summary>
    private BillingException? Translate(string operation, Exception exception)
    {
        switch (exception)
        {
            case BillingException:
                return null; // already translated

            case ApiException<CreateSubscriptionError> ex:
                return FromStatus(operation, ex.StatusCode, ex.Error.Match(
                    onErrorListResponse1: body => body.Errors,
                    otherwise: raw => ReasonsFromRaw(operation, raw)), ex);

            case ApiException<CreateCustomerError> ex:
                return FromStatus(operation, ex.StatusCode, ex.Error.Match(
                    onCustomerErrorResponse1: body => CustomerReasons(body),
                    otherwise: raw => ReasonsFromRaw(operation, raw)), ex);

            case ApiException<FindSubscriptionError> ex:
                return FromStatus(operation, ex.StatusCode, ex.Error.Match(
                    onNoContent: raw => ReasonsFromRaw(operation, raw),
                    otherwise: raw => ReasonsFromRaw(operation, raw)), ex);

            case ApiException<ListProductsForProductFamilyError> ex:
                return FromStatus(operation, ex.StatusCode, ex.Error.Match(
                    onString: text => (IReadOnlyList<string>)new[] { text },
                    otherwise: raw => ReasonsFromRaw(operation, raw)), ex);

            case ApiException<RawError> ex:
                return FromStatus(operation, ex.StatusCode, ReasonsFromRaw(operation, ex.Error), ex);

            case ResponseDeserializationException ex when (int)ex.StatusCode is >= 200 and < 300:
                _logger.LogError(ex, "Maxio {Operation} returned an unreadable {Status} body (target {TargetType}).",
                    operation, (int)ex.StatusCode, ex.TargetType.Name);
                return new BillingUnavailableException(operation,
                    "The billing system returned a response that could not be read.", ex.StatusCode, ex);

            case ResponseDeserializationException ex:
                return FromStatus(operation, ex.StatusCode, Array.Empty<string>(), ex);

            case SdkTimeoutException ex:
                _logger.LogWarning("Maxio {Operation} did not answer within {Timeout}.", operation, ex.Timeout);
                return new BillingUnavailableException(operation, "The billing system did not answer in time.", null, ex);

            case SdkConnectionException ex:
                _logger.LogWarning(ex, "Maxio {Operation} could not be reached.", operation);
                return new BillingUnavailableException(operation, "The billing system could not be reached.", null, ex);

            case AuthSchemeException ex:
                _logger.LogError(ex, "Maxio credentials are not configured for {Operation}.", operation);
                return new BillingUnavailableException(operation, "Billing is not available.", null, ex, retryable: false);

            default:
                return null;
        }
    }

    private BillingException FromStatus(string operation, HttpStatusCode status, IReadOnlyList<string> reasons, Exception cause)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio {Operation} refused with {Status}: {Reasons}", operation, code, string.Join("; ", reasons));

        return code switch
        {
            422 => new BillingRejectedException(operation, status, reasons, cause),
            // Our credentials / our site — the caller did nothing wrong and cannot fix it.
            401 or 403 => new BillingUnavailableException(operation, "Billing is not available.", status, cause, retryable: false),
            // Our quota.
            429 => new BillingUnavailableException(operation, "Billing is temporarily busy. Try again shortly.", status, cause),
            // A reference we built (product family, customer id) the provider does not know: configuration, not the caller.
            404 => new BillingUnavailableException(operation, "The billing catalog is not available.", status, cause, retryable: false),
            >= 400 and < 500 => new BillingUnavailableException(operation, "The billing system could not process the request.", status, cause, retryable: false),
            _ => new BillingUnavailableException(operation, "The billing system is temporarily unavailable.", status, cause),
        };
    }

    private static IReadOnlyList<string> CustomerReasons(CustomerErrorResponse1 body)
    {
        if (body.Errors is null)
        {
            return Array.Empty<string>();
        }

        return body.Errors.Match(
            onCustomerError: error => string.IsNullOrWhiteSpace(error.Customer) ? Array.Empty<string>() : new[] { error.Customer },
            onListOfString: list => list,
            otherwise: _ => (IReadOnlyList<string>)Array.Empty<string>());
    }

    /// <summary>
    /// Best effort: Maxio error bodies are usually <c>{"errors": [...]}</c>. Anything else (HTML from a proxy, etc.)
    /// is logged (truncated) and never passed to the caller.
    /// </summary>
    private IReadOnlyList<string> ReasonsFromRaw(string operation, RawError raw)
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

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Array)
            {
                return errors.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .ToList();
            }
        }
        catch (JsonException)
        {
            // not JSON — fall through
        }

        _logger.LogWarning("Maxio {Operation} answered {Status} with a non-standard body: {Body}",
            operation, (int)raw.StatusCode, text.Length > 500 ? text[..500] : text);
        return Array.Empty<string>();
    }

    private static SubscriptionDetails ToDetails(Subscription subscription) => new(
        subscription.Id!.Value,
        subscription.State?.Value,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit?.Value,
        subscription.CurrentPeriodEndsAt,
        subscription.NextAssessmentAt,
        subscription.ActivatedAt,
        subscription.CanceledAt,
        subscription.Reference,
        subscription.PaymentCollectionMethod?.Value);
}
