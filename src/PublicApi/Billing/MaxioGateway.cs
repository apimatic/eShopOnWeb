using System;
using System.Collections.Generic;
using System.Globalization;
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
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record OfferedPlans(IReadOnlyList<Product> Plans, bool Truncated);

/// <summary>
/// The only place that calls the Maxio SDK. Every call goes through one error ladder and one
/// total time budget; SDK exceptions never leave this class.
/// </summary>
public class MaxioGateway
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(30);
    private const string AbsentMarker = "\u0001absent";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error ladder

    private static string? Join(IReadOnlyList<string>? errors) =>
        errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    /// <summary>Maps a Maxio HTTP status onto the status this API answers with.</summary>
    private BillingException FromStatus(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered {Status}: {Detail}", code, detail);
        if (code is 401 or 403)
            return new BillingException(502, "The billing system is unavailable.", inner);
        if (code == 429)
            return new BillingException(503, "The billing system is busy, try again shortly.", inner);
        if (code == 404)
            return new BillingException(404, detail ?? "The billing system has no such record.", inner);
        if (code is >= 400 and < 500)
            return new BillingException(code == 422 ? 409 : code, detail ?? "The billing system refused the request.", inner);
        return new BillingException(502, "The billing system failed to process the request.", inner);
    }

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, Func<Exception, BillingException?> typed, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TotalBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
        catch (Exception ex) when (typed(ex) is not null)
        {
            throw typed(ex)!;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status}) for {Method} {Uri}", (int)ex.StatusCode, ex.Method, ex.RequestUri);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
        catch (ApiException ex)
        {
            _logger.LogError(ex, "Unexpected Maxio API failure {Status}", (int)ex.StatusCode);
            throw new BillingException(502, "The billing system failed to process the request.", ex);
        }
    }

    /// <summary>Case B operation: ApiException&lt;RawError&gt;.</summary>
    private Task<T> Raw<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct) =>
        Run(call, ex => ex is ApiException<RawError> e ? FromStatus(e.StatusCode, null, e) : null, ct);

    /// <summary>Case A operation with a typed error body.</summary>
    private Task<T> Typed<T, TError>(Func<CancellationToken, Task<T>> call, Func<TError, string?> detail, CancellationToken ct)
        where TError : ApiError =>
        Run(call, ex => ex is ApiException<TError> e ? FromStatus(e.StatusCode, detail(e.Error), e) : null, ct);

    // ---------------------------------------------------------------- reads

    public async Task<Site> ReadSite(CancellationToken ct)
    {
        var r = await Raw(t => _client.Sites.ReadSite(cancellationToken: t), ct);
        return r.Site ?? throw new BillingException(502, "The billing system returned no site.");
    }

    /// <summary>Plans a shopper may subscribe to: not archived, no card required. One list for list, subscribe and switch.</summary>
    public async Task<OfferedPlans> GetOfferedPlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var current = page;
            var batch = await Raw(t => _client.Products.ListProducts(
                new ListProductsRequest { Page = current, PerPage = PerPage }, cancellationToken: t), ct);
            foreach (var b in batch)
            {
                var p = b.Product;
                if (p is not null && p.ArchivedAt is null && p.RequireCreditCard != true) plans.Add(p);
            }
            if (batch.Count < PerPage) return new OfferedPlans(plans, false);
        }
        return new OfferedPlans(plans, true);
    }

    public async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        var r = await Raw(t => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    public async Task<Customer?> FindCustomerByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Run(t => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t),
                ex => ex is ApiException<RawError> { StatusCode: HttpStatusCode.NotFound } ? new BillingException(404, AbsentMarker) : null, ct);
            return r.Customer;
        }
        catch (BillingException ex) when (ex.Status == 404 && ex.Message == AbsentMarker)
        {
            return null; // only an explicit 404 means absent
        }
    }

    /// <summary>True when an open invoice with money due exists (or the answer was cut short, which cannot prove nothing is owed).</summary>
    public async Task<bool> HasOpenInvoiceDue(int subscriptionId, CancellationToken ct)
    {
        for (var page = 1; page <= 10; page++)
        {
            var current = page;
            var r = await Raw(t => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = subscriptionId,
                Status = InvoiceStatus.Open,
                Page = current,
                PerPage = PerPage
            }, cancellationToken: t), ct);
            foreach (var inv in r.Invoices)
            {
                if (inv.DueAmount is { } due &&
                    (!decimal.TryParse(due, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) || d > 0))
                    return true;
            }
            if (r.Invoices.Count < PerPage) return false;
        }
        return true;
    }

    public async Task<IReadOnlyList<SubscriptionComponent>> ListMeteredComponents(int subscriptionId, CancellationToken ct)
    {
        var result = new List<SubscriptionComponent>();
        var batch = await Raw(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct);
        foreach (var b in batch)
        {
            var c = b.Component;
            if (c is not null && c.Kind == ComponentKind.MeteredComponent) result.Add(c);
        }
        return result;
    }

    /// <summary>Usages recorded for a component between two dates (the upper date is inclusive of its midnight).</summary>
    public async Task<(List<Usage> Usages, bool Truncated)> ListUsages(int subscriptionId, int componentId, DateOnly since, DateOnly until, CancellationToken ct)
    {
        var usages = new List<Usage>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var current = page;
            var batch = await Raw(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
            {
                SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                ComponentId = ComponentIdModel.Int(componentId),
                SinceDate = new DateTimeOffset(since.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                UntilDate = new DateTimeOffset(until.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                Page = current,
                PerPage = PerPage
            }, cancellationToken: t), ct);
            foreach (var b in batch)
                if (b.Usage is not null) usages.Add(b.Usage);
            if (batch.Count < PerPage) return (usages, false);
        }
        return (usages, true);
    }

    public async Task<IReadOnlyList<ProductFamily>> ListProductFamilies(CancellationToken ct)
    {
        var r = await Raw(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        var list = new List<ProductFamily>();
        foreach (var f in r)
            if (f.ProductFamily is { ArchivedAt: null } pf) list.Add(pf);
        return list;
    }

    public async Task<ProductPricePoint> ReadPricePoint(int productId, int pricePointId, CancellationToken ct)
    {
        var r = await Raw(t => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(productId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true
        }, cancellationToken: t), ct);
        return r.PricePoint ?? throw new BillingException(502, "The billing system returned no price point.");
    }

    // ---------------------------------------------------------------- writes

    public async Task<Product> CreateProduct(string familyId, string name, string description, long priceInCents, string handle, CancellationToken ct)
    {
        var r = await Typed<ProductResponse, CreateProductError>(t => _client.Products.CreateProduct(new CreateProductRequest
        {
            ProductFamilyId = familyId,
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name,
                    Description = description,
                    PriceInCents = priceInCents,
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    Handle = handle
                }
            }
        }, cancellationToken: t), e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null, ct);
        return r.Product ?? throw new BillingException(502, "The billing system returned no product.");
    }

    public async Task<Product?> FindProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            var r = await Run(t => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t),
                ex => ex is ApiException<RawError> { StatusCode: HttpStatusCode.NotFound } ? new BillingException(404, AbsentMarker) : null, ct);
            return r.Product;
        }
        catch (BillingException ex) when (ex.Status == 404 && ex.Message == AbsentMarker)
        {
            return null;
        }
    }

    public async Task<int> CreateCustomer(string firstName, string lastName, string email, string reference, CancellationToken ct)
    {
        var r = await Typed<CustomerResponse, CreateCustomerError>(t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = firstName, LastName = lastName, Email = email, Reference = reference }
            }
        }, cancellationToken: t), e => e.TryGetCustomerErrorResponse1(out _) ? "The billing system rejected the customer details." : null, ct);
        return r.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
    }

    public async Task<Subscription> CreateSubscription(string productHandle, int customerId, CollectionMethod method, string reference, CancellationToken ct)
    {
        var r = await Typed<SubscriptionResponse, CreateSubscriptionError>(t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = productHandle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = method,
                    Reference = reference
                }
            }
        }, cancellationToken: t), e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null, ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    public async Task<Subscription?> FindSubscriptionByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Run(t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t),
                ex => ex is ApiException<FindSubscriptionError> e && e.Error.TryGetNoContent(out _) ? new BillingException(404, AbsentMarker) : null, ct);
            return r.Subscription;
        }
        catch (BillingException ex) when (ex.Status == 404 && ex.Message == AbsentMarker)
        {
            return null;
        }
    }

    private static string? Errors(UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null;

    public async Task<Subscription> SwitchPlan(int id, string handle, CancellationToken ct)
    {
        var r = await Typed<SubscriptionResponse, UpdateSubscriptionError>(t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
        }, cancellationToken: t), Errors, ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    public async Task<Subscription> SetNextBilling(int id, DateTimeOffset at, CancellationToken ct)
    {
        var r = await Typed<SubscriptionResponse, UpdateSubscriptionError>(t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
        }, cancellationToken: t), Errors, ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    public async Task<Subscription> Pause(int id, CancellationToken ct)
    {
        var r = await Typed<SubscriptionResponse, PauseSubscriptionError>(t => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null, ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    public async Task<Subscription> Resume(int id, CancellationToken ct)
    {
        var r = await Typed<SubscriptionResponse, ResumeSubscriptionError>(t => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null, ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    public async Task<Subscription> Cancel(int id, CancellationToken ct)
    {
        var r = await Typed<SubscriptionResponse, CancelSubscriptionError>(t => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id }, new RequestOptions { MaxRetries = 0 }, t),
            e => e.TryGetCancelSubscriptionErrorResponse(out _) ? "The billing system refused to cancel this subscription." : null, ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    public async Task<Subscription> Reactivate(int id, CancellationToken ct)
    {
        var r = await Typed<SubscriptionResponse, ReactivateSubscriptionError>(t => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, new RequestOptions { MaxRetries = 0 }, t),
            e => e.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : null, ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    public async Task<IReadOnlyList<CurrencyPrice>> CreateCurrencyPrice(int pricePointId, string currency, int price, CancellationToken ct)
    {
        var r = await Typed<CurrencyPricesResponse, CreateProductCurrencyPricesError>(t => _client.ProductPricePoints.CreateProductCurrencyPrices(
            new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = price, Role = CurrencyPriceRole.Baseline }]
                }
            }, cancellationToken: t),
            e => e.TryGetErrorArrayMapResponse1(out _) ? "The billing system rejected this currency price." : null, ct);
        return r.CurrencyPrices;
    }

    public async Task<IReadOnlyList<CurrencyPrice>> UpdateCurrencyPrice(int pricePointId, int currencyPriceId, double price, CancellationToken ct)
    {
        var r = await Typed<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(t => _client.ProductPricePoints.UpdateProductCurrencyPrices(
            new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = price }] }
            }, cancellationToken: t),
            e => e.TryGetErrorArrayMapResponse1(out _) ? "The billing system rejected this currency price." : null, ct);
        return r.CurrencyPrices;
    }
}
