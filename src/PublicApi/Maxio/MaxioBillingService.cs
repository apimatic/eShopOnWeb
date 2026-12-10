using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A refusal the endpoint answers with a 4xx (or 5xx for unknown outcomes) and a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, int? Interval, string? IntervalUnit, string? Brand);

public record SubscriptionDto(int Id, string? State, bool Paid, string? PlanHandle, string? PlanName, long? BalanceInCents,
    DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt, string? Currency);

public record UsageEntryDto(long? Id, decimal Quantity, DateTimeOffset? CreatedAt, string? Memo);
public record ComponentUsageDto(int? ComponentId, string? Name, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usages);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);

/// <summary>All Maxio calls of the PublicApi live here. Maxio is the system of record; nothing is stored locally.</summary>
public class MaxioBillingService
{
    // Total budget for one request, enforced with the caller's cancellation token on every SDK call.
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const int PerPage = 200;
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------- error plumbing ----------

    private static string Describe(object? body)
    {
        if (body is ErrorListResponse1 l) return string.Join("; ", l.Errors);
        if (body is null) return "Maxio rejected the request.";
        if (body is ErrorArrayMapResponse1 { Errors: { } map })
        {
            var parts = map.SelectMany(kv => kv.Value.ValueKind == JsonValueKind.Array
                    ? kv.Value.EnumerateArray().Select(v => $"{kv.Key}: {v}")
                    : new[] { $"{kv.Key}: {kv.Value}" })
                .Distinct();
            return string.Join("; ", parts);
        }
        try { return JsonSerializer.Serialize(body); } catch { return "Maxio rejected the request."; }
    }

    private static BillingException FromStatus(System.Net.HttpStatusCode code, string reason)
    {
        var n = (int)code;
        // Maxio's own credentials/quota problems are ours, not the caller's.
        if (n is 401 or 403 or 429) return new BillingException(502, "Billing system unavailable.");
        if (n == 404) return new BillingException(404, reason);
        if (n >= 400 && n < 500) return new BillingException(n == 422 ? 422 : 400, reason);
        return new BillingException(502, "Billing system error.");
    }

    /// <summary>Runs one Maxio call; <paramref name="body"/> pulls the typed error body (Case A) out of the operation's error.</summary>
    private async Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, object?>? body = null, bool write = false)
        where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex)
        {
            object? b = null;
            try { b = body?.Invoke(ex.Error); } catch { }
            var reason = b is null && ex.Error.TryGetRawError(out var raw) ? SafeRaw(raw) : Describe(b);
            _logger.LogWarning("Maxio {Method} {Status}: {Reason}", ex.Method, (int)ex.StatusCode, reason);
            throw FromStatus(ex.StatusCode, reason);
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException or AuthSchemeException)
        {
            throw Translate(ex, write);
        }
    }

    private async Task<T> CallRaw<T>(Func<Task<T>> call, bool write = false)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex)
        {
            var reason = SafeRaw(ex.Error);
            _logger.LogWarning("Maxio {Method} {Status}: {Reason}", ex.Method, (int)ex.StatusCode, reason);
            throw FromStatus(ex.StatusCode, reason);
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException or AuthSchemeException)
        {
            throw Translate(ex, write);
        }
    }

    private static string SafeRaw(RawError raw)
    {
        try { return raw.ReadAsString() is { Length: > 0 } s && s.Length < 500 ? s : "Maxio rejected the request."; }
        catch { return "Maxio rejected the request."; }
    }

    private BillingException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rd:
                _logger.LogError(ex, "Maxio response unreadable ({Status})", (int)rd.StatusCode);
                return (int)rd.StatusCode is >= 200 and < 300
                    ? new BillingException(502, write ? "The outcome is unknown: the billing system's answer could not be read." : "The billing system's answer could not be read.", ex)
                    : FromStatus(rd.StatusCode, "Maxio rejected the request.");
            case ApiException api:
                return FromStatus(api.StatusCode, "Maxio rejected the request.");
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new BillingException(504, write
                    ? "The billing system did not answer; the outcome is unknown, check the subscription before retrying."
                    : "The billing system did not answer in time.", ex);
            default:
                _logger.LogError(ex, "Maxio authentication/configuration failure");
                return new BillingException(502, "Billing system unavailable.", ex);
        }
    }

    /// <summary>Wraps an operation in the total budget and the uniform error ladder.</summary>
    public async Task<T> Run<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> op)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try { return await op(cts.Token); }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time; the outcome of a change may be unknown.");
        }
    }

    // ---------- plans ----------

    private static PlanDto ToPlan(Product p) => new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description,
        (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    public async Task<IReadOnlyList<PlanDto>> ListPlans(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingException(502, "Too many plans to list.");
            var batch = await CallRaw(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct));
            plans.AddRange(batch.Select(b => b.Product).Where(p => p.Id is not null && !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null).Select(ToPlan));
            if (batch.Count < PerPage) break;
        }
        return plans;
    }

    private async Task<Product> FindProductByHandle(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, $"There is no plan with handle '{handle}'.");
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException or AuthSchemeException)
        {
            throw Translate(ex, false);
        }
    }

    // ---------- customer link ----------

    private static string FirstOf(string email) => email.Split('@')[0] is { Length: > 0 } s ? s : "Shopper";

    private async Task<Customer> FindOrCreateCustomer(string reference, CancellationToken ct)
    {
        var existing = await FindCustomer(reference, ct);
        if (existing is not null) return existing;

        var user = await _users.FindByNameAsync(reference);
        var email = user?.Email ?? reference;
        try
        {
            var created = await Call<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = FirstOf(email), LastName = "Shopper", Email = email, Reference = reference },
                    },
                }, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponse1(out var v) ? v : null, write: true);
            return created.Customer;
        }
        catch (BillingException)
        {
            // a concurrent first request may have created it
            var again = await FindCustomer(reference, ct);
            if (again is not null) return again;
            throw;
        }
    }

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException or AuthSchemeException)
        {
            throw Translate(ex, false);
        }
    }

    // ---------- subscriptions ----------

    private async Task<Subscription> ReadOwned(string caller, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadAny(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, caller, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadAny(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException or AuthSchemeException)
        {
            throw Translate(ex, false);
        }
    }

    private async Task<bool> OwesNothing(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is null || sub.BalanceInCents != 0) return false;
        // Under invoice-based billing the balance can be 0 while an invoice is still open.
        for (var page = 1; page <= MaxPages; page++)
        {
            var res = await CallRaw(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct));
            if (res.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && d > 0))
                return false;
            if (res.Invoices.Count < PerPage) return true;
        }
        throw new BillingException(502, "Too many open invoices to evaluate the balance.");
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct) => new(
        s.Id ?? 0, s.State?.Value, await OwesNothing(s, ct), s.Product?.Handle, s.Product?.Name, s.BalanceInCents,
        s.CurrentPeriodEndsAt, s.CanceledAt, s.Currency);

    public async Task<SubscriptionDto> Get(string caller, int subscriptionId, CancellationToken ct)
        => await ToDto(await ReadOwned(caller, subscriptionId, ct), ct);

    public async Task<SubscriptionDto> Subscribe(string caller, string planHandle, CancellationToken ct)
    {
        var product = await FindProductByHandle(planHandle, ct);
        if (product.ArchivedAt is not null) throw new BillingException(422, "That plan is no longer available.");

        var customer = await FindOrCreateCustomer(caller, ct);

        // A repeat of the same request answers with the subscription the shopper already holds on this plan.
        var all = await CallRaw(() => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: ct));
        var held = all.Select(a => a.Subscription).FirstOrDefault(s => s.Product?.Handle == planHandle && !IsEnded(s));
        if (held is not null) return await ToDto(held, ct);

        var created = await Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
            () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customer.Id,
                        PaymentCollectionMethod = CollectionMethod.Remittance,
                    },
                },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var v) ? v : null, write: true);
        return await ToDto(created.Subscription, ct);
    }

    private static bool IsEnded(Subscription s) => s.State is { } st && (st == SubscriptionState.Canceled || st == SubscriptionState.Expired);

    public async Task<SubscriptionDto> Pause(string caller, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(caller, id, ct);
        if (sub.State == SubscriptionState.OnHold) return await ToDto(sub, ct);
        var res = await Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var v) ? v : null, write: true);
        return await ToDto(res.Subscription, ct);
    }

    public async Task<SubscriptionDto> Resume(string caller, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(caller, id, ct);
        if (sub.State != SubscriptionState.OnHold) return await ToDto(sub, ct);
        var res = await Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var v) ? v : null, write: true);
        return await ToDto(res.Subscription, ct);
    }

    public async Task<SubscriptionDto> Cancel(string caller, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(caller, id, ct);
        if (sub.State == SubscriptionState.Canceled) return await ToDto(sub, ct);
        var res = await Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() },
            }, cancellationToken: ct),
            e => e.TryGetCancelSubscriptionErrorResponse(out var v) ? v : null, write: true);
        return await ToDto(res.Subscription, ct);
    }

    public async Task<SubscriptionDto> Restart(string caller, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(caller, id, ct);
        if (sub.State is not null && sub.State != SubscriptionState.Canceled && sub.State != SubscriptionState.Expired
            && sub.State != SubscriptionState.Unpaid && sub.State != SubscriptionState.TrialEnded)
            return await ToDto(sub, ct); // already running
        var res = await Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var v) ? v : null, write: true);
        return await ToDto(res.Subscription, ct);
    }

    public async Task<SubscriptionDto> Switch(string caller, int id, string planHandle, CancellationToken ct)
    {
        var sub = await ReadOwned(caller, id, ct);
        var product = await FindProductByHandle(planHandle, ct);
        if (product.ArchivedAt is not null) throw new BillingException(422, "That plan is no longer available.");
        if (sub.Product?.Handle == planHandle) return await ToDto(sub, ct);

        SubscriptionResponse res;
        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
        {
            res = await Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = planHandle, PreservePeriod = true },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var v) ? v : null, write: true);
        }
        else
        {
            // Migration is refused outside active/trialing (cancelled, paused, ...): re-point the subscription instead.
            res = await Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var v) ? v : null, write: true);
        }

        if (res.Subscription.Product?.Handle != planHandle)
        {
            // the change may be scheduled rather than applied; read what Maxio holds now
            var fresh = await ReadOwned(caller, id, ct);
            if (fresh.Product?.Handle != planHandle)
                throw new BillingException(422, "The billing system did not move the subscription onto the new plan.");
            return await ToDto(fresh, ct);
        }
        return await ToDto(res.Subscription, ct);
    }

    // ---------- usage ----------

    private static decimal Qty(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    public async Task<UsageDto> UsageForDay(string caller, int id, DateTime day, CancellationToken ct)
    {
        await ReadOwned(caller, id, ct);
        var comps = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        var result = new List<ComponentUsageDto>();
        var since = new DateTimeOffset(DateTime.SpecifyKind(day.Date, DateTimeKind.Utc));
        var until = since.AddDays(1);
        foreach (var comp in comps.Select(c => c.Component).Where(c => c.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null))
        {
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) throw new BillingException(502, "Too much usage to return for one day.");
                var batch = await CallRaw(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(comp.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct));
                entries.AddRange(batch.Select(b => new UsageEntryDto(b.Usage.Id, Qty(b.Usage.Quantity), b.Usage.CreatedAt, b.Usage.Memo)));
                if (batch.Count < PerPage) break;
            }
            result.Add(new ComponentUsageDto(comp.ComponentId, comp.Name, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    // ---------- staff ----------

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        var s = string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return s.Length == 0 ? "plan" : s;
    }

    public async Task<PlanDto> CreatePlan(string name, decimal monthlyPrice, string brand, CancellationToken ct)
    {
        var catalogBrand = (await _brands.ListAsync(ct)).FirstOrDefault(b => string.Equals(b.Brand, brand?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(422, $"'{brand}' is not a brand in the shop's catalog.");

        var families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var family = families.Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && string.Equals(f.Name, catalogBrand.Brand, StringComparison.OrdinalIgnoreCase));
        if (family?.Id is null)
        {
            var made = await Call<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = catalogBrand.Brand } },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var v) ? v : null, write: true);
            family = made.ProductFamily;
        }

        var handle = Slug(name);
        var created = await Call<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
            () => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = family!.Id!.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = handle,
                        Description = name.Trim(),
                        PriceInCents = (long)Math.Round(monthlyPrice * 100m, MidpointRounding.AwayFromZero),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                    },
                },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var v) ? v : null, write: true);
        return ToPlan(created.Product);
    }

    private async Task<CurrencyPricesResponse> UpdatePrices(int pricePointId, IEnumerable<CurrencyPrice> prices, decimal price, CancellationToken ct)
        => await Call<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError>(
            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = prices.Select(e => new UpdateCurrencyPrice { Id = e.Id!.Value, Price = (double)price }).ToList(),
                },
            }, cancellationToken: ct),
            e => e.TryGetErrorArrayMapResponse1(out var v) ? v : null, write: true);

    public async Task<object> AddCurrencyPrice(int planId, string currency, decimal price, CancellationToken ct)
    {
        var product = (await CallRaw(() => _client.Products.ReadProduct(new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point to price.");
        var code = currency.Trim().ToUpperInvariant();

        // update when the currency is already priced, create otherwise
        var pp = await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: ct));
        var existing = pp.PricePoint.CurrencyPrices?.Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Id is not null).ToList();

        CurrencyPricesResponse res;
        if (existing is { Count: > 0 })
        {
            res = await UpdatePrices(pricePointId, existing, price, ct);
        }
        else
        {
            res = await Call<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)Math.Round(price, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var v) ? v : null, write: true);
            if (price != Math.Round(price))
            {
                // the create call only carries whole units: set the exact amount with an update
                var ids = res.CurrencyPrices.Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Id is not null).ToList();
                if (ids.Count > 0) res = await UpdatePrices(pricePointId, ids, price, ct);
            }
        }

        return new
        {
            planId,
            prices = res.CurrencyPrices.Select(c => new { currency = c.Currency, price = c.Price, role = c.Role?.Value }),
        };
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, DateTime date, CancellationToken ct)
    {
        await ReadAny(id, ct);
        // Noon UTC keeps the calendar day for sites within roughly +-12h of UTC (Maxio reads a bare date as noon site time).
        var at = new DateTimeOffset(DateTime.SpecifyKind(date.Date.AddHours(12), DateTimeKind.Utc));
        var res = await Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var v) ? v : null, write: true);
        return await ToDto(res.Subscription, ct);
    }
}
