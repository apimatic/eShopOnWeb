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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that fronts the Maxio Advanced Billing SDK. Maxio is the system of record: the user ↔ customer ↔
/// subscription mapping is held there (customer and subscription <c>reference</c>), not in a local store, so a repeat
/// is always settled against the provider's own record.
/// </summary>
public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    /// <summary>The whole-call budget for one inbound request, shared by every SDK call it makes.</summary>
    internal static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    /// <summary>The provider's maximum page size for product listing.</summary>
    public const int CatalogPageSize = 200;

    /// <summary>Backstop for the catalog walk, independent of the provider signalling the end.</summary>
    public const int CatalogMaxPages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;
    private readonly SemaphoreSlim _siteLock = new(1, 1);
    private volatile MaxioAdvancedBilling.Models.Enums.CollectionMethod? _invoicedCollectionMethod;

    public MaxioSubscriptionBillingService(
        MaxioAdvancedBillingClient client,
        Converge converge,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings;
        _logger = logger;
    }

    public Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken) =>
        BoundedAsync("list plans", cancellationToken, readToken => ReadCatalogAsync(readToken));

    public async Task<ShopperSubscription> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(shopper);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.InvalidRequest, "A planHandle is required.");
        }

        planHandle = planHandle.Trim();

        return await BoundedAsync("subscribe", cancellationToken, async (readToken, writeToken) =>
        {
            // Invariant: the plan must be one this store offers (a product of the configured family), not merely a
            // product that exists somewhere on the site.
            var catalog = await ReadCatalogAsync(readToken);
            var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
            if (plan is null)
            {
                throw catalog.IsComplete
                    ? new SubscriptionBillingException(SubscriptionBillingErrorKind.InvalidRequest, $"Plan '{planHandle}' is not offered.")
                    : new SubscriptionBillingException(SubscriptionBillingErrorKind.CatalogIncomplete,
                        "The plan catalog could not be read completely, so the plan could not be confirmed. Try again later.");
            }

            if (plan.RequiresPaymentMethod)
            {
                // This store captures no card/bank details, and Maxio refuses such a signup without one.
                throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Rejected,
                    $"Plan '{planHandle}' requires a payment method, which this store cannot collect yet.");
            }

            // No card is captured, so the signup must not be charged automatically: it is invoiced instead, with
            // the collection method the site's architecture allows (rules createSubscription.1/.19/.40).
            var collectionMethod = await GetInvoicedCollectionMethodAsync(readToken);

            // Writes (and the finds that settle them) run on the budget alone: a caller hanging up must not cut a
            // write the provider may already be carrying out — its retry then finds the record.
            var customer = await EnsureCustomerAsync(shopper, writeToken);
            var subscription = await EnsureSubscriptionAsync(shopper.Reference, customer, plan.Handle, collectionMethod, writeToken);
            return ToShopperSubscription(subscription);
        });
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string shopperReference, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(shopperReference))
        {
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.UnknownShopper, "The caller could not be identified.");
        }

        return await BoundedAsync<IReadOnlyList<ShopperSubscription>>("list my subscriptions", cancellationToken, async readToken =>
        {
            var customer = await FindCustomerAsync(shopperReference, readToken);
            if (customer?.Id is not int customerId)
            {
                return Array.Empty<ShopperSubscription>();
            }

            // The customer id comes only from the lookup for the caller's own reference, never from the caller.
            var responses = await _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: readToken);

            return responses
                .Select(r => r.Subscription)
                .OfType<MaxioAdvancedBilling.Models.Subscription>()
                .Select(ToShopperSubscription)
                .OrderByDescending(s => s.CreatedAt)
                .ToList();
        });
    }

    // ---- Catalog -------------------------------------------------------------------------------------------------

    private async Task<SubscriptionPlanCatalog> ReadCatalogAsync(CancellationToken ct)
    {
        var familyHandle = _settings.Value.ProductFamilyHandle!;
        var plans = new List<SubscriptionPlan>();

        // ListProductsForProductFamily is not a Pageable: one page per call, so the walk is ours to bound.
        for (var page = 1; page <= CatalogMaxPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Page = page,
                    PerPage = CatalogPageSize,
                },
                cancellationToken: ct);

            foreach (var product in products.Select(r => r.Product))
            {
                // Archived products are excluded by the provider (IncludeArchived is not sent); guard anyway.
                if (product is null || product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Id,
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description,
                    product.PriceInCents ?? 0,
                    product.Interval,
                    product.IntervalUnit?.Value,
                    product.RequireCreditCard ?? false));
            }

            if (products.Count < CatalogPageSize)
            {
                return new SubscriptionPlanCatalog(plans, IsComplete: true);
            }
        }

        _logger.LogWarning("Maxio plan catalog walk for family {FamilyHandle} stopped at its cap of {MaxPages} pages; result is partial.",
            familyHandle, CatalogMaxPages);
        return new SubscriptionPlanCatalog(plans, IsComplete: false);
    }

    // ---- Site architecture -----------------------------------------------------------------------------------------

    /// <summary>
    /// The invoiced (not auto-charged) collection method this site accepts: <c>remittance</c> on Relationship
    /// Invoicing sites, <c>invoice</c> on legacy statement-based sites. Read once per process; a failed read is not
    /// cached.
    /// </summary>
    private async Task<MaxioAdvancedBilling.Models.Enums.CollectionMethod> GetInvoicedCollectionMethodAsync(CancellationToken ct)
    {
        if (_invoicedCollectionMethod is { } known)
        {
            return known;
        }

        await _siteLock.WaitAsync(ct);
        try
        {
            if (_invoicedCollectionMethod is { } raced)
            {
                return raced;
            }

            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            var method = site.RelationshipInvoicingEnabled switch
            {
                true => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
                false => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice,
                null => throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                    "Billing is temporarily unavailable."),
            };

            _logger.LogInformation("Maxio site uses {Architecture}; signups are invoiced with collection method {Method}.",
                site.RelationshipInvoicingEnabled == true ? "Relationship Invoicing" : "statements", method.Value);
            _invoicedCollectionMethod = method;
            return method;
        }
        finally
        {
            _siteLock.Release();
        }
    }

    // ---- Customer (REPEATS row 1) --------------------------------------------------------------------------------

    private async Task<MaxioAdvancedBilling.Models.Customer> EnsureCustomerAsync(BillingShopper shopper, CancellationToken ct)
    {
        var result = await _converge.OnceAsync(
            "customer:" + shopper.Reference,
            find: token => FindCustomerAsync(shopper.Reference, token),
            write: async token =>
            {
                var response = await _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                        {
                            Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                            {
                                FirstName = shopper.FirstName,
                                LastName = shopper.LastName,
                                Email = shopper.Email,
                                Reference = shopper.Reference,
                            },
                        },
                    },
                    cancellationToken: token);
                return response.Customer is { Id: not null } created && ReferenceMatches(created.Reference, shopper.Reference)
                    ? created
                    : null; // unreadable success: settled by the re-find
            },
            isAmbiguous: IsAmbiguousWriteFailure,
            ct);

        _logger.LogInformation("Maxio customer {CustomerId} {Outcome} for the caller.", result.Value.Id, result.Outcome);
        return result.Value;
    }

    private async Task<MaxioAdvancedBilling.Models.Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        MaxioAdvancedBilling.Models.CustomerResponse response;
        try
        {
            response = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // no customer holds this reference
        }

        var customer = response.Customer;
        if (customer?.Id is null || !ReferenceMatches(customer.Reference, reference))
        {
            // Never treat an unexpected answer as "absent": that would turn it into a duplicate create.
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                "The billing provider returned an unexpected customer record.");
        }

        return customer;
    }

    // ---- Subscription (REPEATS row 2) ----------------------------------------------------------------------------

    private async Task<MaxioAdvancedBilling.Models.Subscription> EnsureSubscriptionAsync(
        string shopperReference, MaxioAdvancedBilling.Models.Customer customer, string planHandle,
        MaxioAdvancedBilling.Models.Enums.CollectionMethod collectionMethod, CancellationToken ct)
    {
        // The intent: this shopper, this plan. Sent as the subscription's reference so the provider holds it.
        var subscriptionReference = $"{shopperReference}:{planHandle}";
        var customerId = customer.Id!.Value;

        var result = await _converge.OnceAsync(
            "subscription:" + subscriptionReference,
            find: token => FindSubscriptionAsync(subscriptionReference, customerId, token),
            write: async token =>
            {
                var response = await _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                        {
                            Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                Reference = subscriptionReference,
                                PaymentCollectionMethod = collectionMethod,
                            },
                        },
                    },
                    cancellationToken: token);
                return response.Subscription is { Id: not null } created && ReferenceMatches(created.Reference, subscriptionReference)
                    ? created
                    : null; // unreadable success: settled by the re-find
            },
            isAmbiguous: IsAmbiguousWriteFailure,
            ct);

        _logger.LogInformation("Maxio subscription {SubscriptionId} for customer {CustomerId} {Outcome} (state {State}).",
            result.Value.Id, customerId, result.Outcome, result.Value.State?.Value);
        return result.Value;
    }

    private async Task<MaxioAdvancedBilling.Models.Subscription?> FindSubscriptionAsync(string reference, int customerId, CancellationToken ct)
    {
        MaxioAdvancedBilling.Models.SubscriptionResponse response;
        try
        {
            response = await _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null; // 404: no subscription holds this reference
        }

        var subscription = response.Subscription;
        if (subscription?.Id is null || !ReferenceMatches(subscription.Reference, reference))
        {
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                "The billing provider returned an unexpected subscription record.");
        }

        if (subscription.Customer?.Id is int ownerId && ownerId != customerId)
        {
            // The key is held by someone else's subscription: never hand another customer's record to this caller.
            _logger.LogError("Maxio subscription {SubscriptionId} carries the caller's reference but belongs to customer {OwnerId}, not {CustomerId}.",
                subscription.Id, ownerId, customerId);
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                "The subscription could not be reconciled with the billing provider.");
        }

        return subscription;
    }

    // ---- Shared boundary -----------------------------------------------------------------------------------------

    /// <summary>
    /// A write failure that may mean the record exists, was taken, or landed anyway: any provider answer (including a
    /// refusal for a taken reference, a 5xx after acting, or an unreadable body) and any dropped connection or timeout.
    /// Our own credentials failing is not one — a re-find cannot help.
    /// </summary>
    private static bool IsAmbiguousWriteFailure(Exception ex) => ex switch
    {
        ApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => false,
        ApiException => true,
        SdkConnectionException => true, // includes SdkTimeoutException
        _ => false,
    };

    private static bool ReferenceMatches(string? actual, string expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private Task<T> BoundedAsync<T>(string operation, CancellationToken callerToken, Func<CancellationToken, Task<T>> read) =>
        BoundedAsync(operation, callerToken, (readToken, _) => read(readToken));

    /// <summary>
    /// The single home of the call budget and the exception ladder. Every SDK call in one inbound request shares one
    /// budget; reads also stop when the caller disconnects, writes run on the budget alone.
    /// </summary>
    private async Task<T> BoundedAsync<T>(string operation, CancellationToken callerToken,
        Func<CancellationToken, CancellationToken, Task<T>> body)
    {
        using var budget = new CancellationTokenSource(CallBudget);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, callerToken);
        try
        {
            return await body(read.Token, budget.Token);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Operation} exceeded its {Budget} budget.", operation, CallBudget);
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Timeout,
                "The billing provider did not answer in time. Retrying is safe.");
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(operation, ex);
        }
    }

    private SubscriptionBillingException Translate(string operation, Exception ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e:
                return e.Error.Match(
                    onErrorListResponse1: body => Rejected(operation, e, body.Errors),
                    otherwise: _ => FromStatus(operation, e));

            case ApiException<CreateCustomerError> e:
                return e.Error.Match(
                    onCustomerErrorResponse1: body => Rejected(operation, e, CustomerErrorMessages(body.Errors)),
                    otherwise: _ => FromStatus(operation, e));

            case ApiException<ListProductsForProductFamilyError> e:
                return e.Error.Match(
                    onString: _ =>
                    {
                        // 404: the configured family does not exist on this site — our configuration, not the caller's.
                        _logger.LogError("Maxio product family {FamilyHandle} was not found ({Status}). Check Maxio:ProductFamilyHandle.",
                            _settings.Value.ProductFamilyHandle, (int)e.StatusCode);
                        return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                            "Subscription plans are not available.", e.StatusCode, e);
                    },
                    otherwise: _ => FromStatus(operation, e));

            case ResponseDeserializationException e:
                _logger.LogError(e, "Maxio {Operation} returned a body that could not be read ({Status}, {TargetType}).",
                    operation, (int)e.StatusCode, e.TargetType.Name);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                    "The billing provider returned a response that could not be processed.", e.StatusCode, e);

            case ApiException e: // ApiException<RawError> and any other typed error's undeclared status
                return FromStatus(operation, e);

            case SdkTimeoutException e:
                _logger.LogWarning(e, "Maxio {Operation} timed out after {Timeout}.", operation, e.Timeout);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.Timeout,
                    "The billing provider did not answer in time. Retrying is safe.", innerException: e);

            case SdkConnectionException e:
                _logger.LogWarning(e, "Maxio {Operation} could not reach the provider.", operation);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                    "The billing provider is unreachable. Retrying is safe.", innerException: e);

            case AuthSchemeException e:
                _logger.LogError(e, "Maxio {Operation}: credentials are missing or could not be applied.", operation);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                    "Billing is temporarily unavailable.", innerException: e);

            default:
                _logger.LogError(ex, "Maxio {Operation} failed unexpectedly.", operation);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderUnavailable,
                    "Billing is temporarily unavailable.", innerException: ex);
        }
    }

    private SubscriptionBillingException Rejected(string operation, ApiException ex, IReadOnlyList<string> errors)
    {
        _logger.LogWarning("Maxio {Operation} was rejected ({Status}): {Errors}", operation, (int)ex.StatusCode, string.Join("; ", errors));
        var detail = errors.Count > 0 ? string.Join(" ", errors) : "The billing provider rejected the request.";
        return new SubscriptionBillingException(SubscriptionBillingErrorKind.Rejected, detail, ex.StatusCode, ex);
    }

    private SubscriptionBillingException FromStatus(string operation, ApiException ex)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio {Operation} failed with HTTP {Status}.", operation, status);
        var (kind, message) = status switch
        {
            // Our credentials or our quota: the caller did nothing wrong and cannot fix it.
            401 or 403 => (SubscriptionBillingErrorKind.ProviderUnavailable, "Billing is temporarily unavailable."),
            429 => (SubscriptionBillingErrorKind.ProviderBusy, "Billing is busy. Try again shortly."),
            // The provider refused the request on its merits.
            >= 400 and < 500 => (SubscriptionBillingErrorKind.Rejected, "The billing provider rejected the request."),
            _ => (SubscriptionBillingErrorKind.ProviderUnavailable, "Billing is temporarily unavailable."),
        };
        return new SubscriptionBillingException(kind, message, ex.StatusCode, ex);
    }

    private static IReadOnlyList<string> CustomerErrorMessages(MaxioAdvancedBilling.Models.AnyOf.Errors1? errors) =>
        errors is null
            ? Array.Empty<string>()
            : errors.Match<IReadOnlyList<string>>(
                onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer },
                onListOfString: list => list,
                otherwise: _ => Array.Empty<string>());

    private static ShopperSubscription ToShopperSubscription(MaxioAdvancedBilling.Models.Subscription s) => new(
        s.Id,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.Product?.Interval,
        s.Product?.IntervalUnit?.Value,
        s.State?.Value,
        s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CurrentPeriodEndsAt,
        s.CreatedAt);
}
