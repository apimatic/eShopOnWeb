using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using SdkProduct = MaxioAdvancedBilling.Models.Product;
using SdkSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class BillingService
{
    public static string CustomerReference(string userName) => "eshop:" + userName.Trim().ToLowerInvariant();

    private static string FamilyHandle(int brandId) => $"brand-{brandId}";

    private static bool BillsOn(SdkSubscription? s, DateOnly day) =>
        s?.NextAssessmentAt is DateTimeOffset a && DateOnly.FromDateTime(a.DateTime) == day
        && s.CurrentPeriodEndsAt is DateTimeOffset e && DateOnly.FromDateTime(e.DateTime) == day;

    private static bool IsLive(SubscriptionState? state) =>
        state != null && state != SubscriptionState.Canceled && state != SubscriptionState.Expired
        && state != SubscriptionState.FailedToCreate && state != SubscriptionState.Pending
        && state != SubscriptionState.AwaitingSignup && state != SubscriptionState.Assessing
        && state != SubscriptionState.Paused && state != SubscriptionState.OnHold;

    private static string StateText(SdkSubscription s) => s.State?.Value.Replace('_', ' ') ?? "in an unknown state";

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '-').ToArray();
        var s = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (s.Length == 0) throw new BillingException(400, "The plan name needs letters or digits.");
        return s.Length > 60 ? s[..60].TrimEnd('-') : s;
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    /// <summary>The account's UTC offset, read from the timestamps Maxio returned for this subscription.</summary>
    private static TimeSpan AccountOffset(SdkSubscription s)
    {
        var stamp = s.CurrentPeriodEndsAt ?? s.NextAssessmentAt ?? s.CurrentPeriodStartedAt ?? s.CreatedAt ?? s.UpdatedAt ?? s.CanceledAt;
        return stamp?.Offset ?? throw new BillingException(502, "The billing account's time zone could not be determined.");
    }

    private static PlanDto ToPlan(SdkProduct p, IReadOnlyDictionary<int, string> brands, string? currency)
    {
        int? brandId = null;
        string? brand = null;
        var fh = p.ProductFamily?.Handle;
        if (fh != null && fh.StartsWith("brand-", StringComparison.Ordinal) && int.TryParse(fh[6..], out var id) && brands.TryGetValue(id, out var bn))
        {
            brandId = id;
            brand = bn;
        }
        return new PlanDto(p.Id ?? 0, p.Handle ?? string.Empty, p.Name ?? string.Empty, (p.PriceInCents ?? 0) / 100m, currency, brandId, brand);
    }

    private async Task<SubscriptionDto> ToDtoAsync(SdkSubscription s, Site site, CancellationToken t)
    {
        var balance = s.BalanceInCents ?? 0;
        var paid = balance <= 0;
        // On a Relationship Invoicing site the money owed sits on open invoices, so they are checked as well.
        if (paid && site.RelationshipInvoicingEnabled == true && s.Id is int id)
            paid = !await HasOpenDueInvoiceAsync(id, t);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name, paid, balance, s.Currency,
            s.NextAssessmentAt, s.CanceledAt);
    }

    private async Task<bool> HasOpenDueInvoiceAsync(int subscriptionId, CancellationToken t)
    {
        for (var page = 1; page <= 10; page++)
        {
            var pageNo = page;
            var r = await Call("ListInvoices", (o, c) => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = subscriptionId, Status = InvoiceStatus.Open, Page = pageNo, PerPage = PageSize,
            }, o, c), t);
            var list = r.Invoices ?? [];
            if (list.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0)) return true;
            if (list.Count < PageSize) return false;
        }
        throw new BillingException(502, "The balance of the subscription could not be fully determined.");
    }

    /// <summary>Reads a subscription and proves it is the caller's; anything else is "not found".</summary>
    private async Task<SdkSubscription> ReadOwnedAsync(string userName, int subscriptionId, CancellationToken t)
    {
        var r = await Call("ReadSubscription",
            (o, c) => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, o, c), t,
            notFound: "There is no such subscription.");
        var s = r.Subscription;
        if (s == null || !string.Equals(s.Customer?.Reference, CustomerReference(userName), StringComparison.Ordinal))
            throw new BillingException(404, "There is no such subscription.");   // never reveal other shoppers' subscriptions
        return s;
    }

    private Func<Task<SubscriptionResponse?>> SettleState(int id, CancellationToken t, Func<SubscriptionState?, bool> reached) => async () =>
    {
        var again = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, null, t);
        return reached(again.Subscription?.State) ? again : null;
    };

    // ---------------------------------------------------------- Maxio reads

    private async Task<Site> ReadSiteAsync(CancellationToken t)
    {
        var r = await Call("ReadSite", (o, c) => _client.Sites.ReadSite(o, c), t);
        return r.Site ?? throw new BillingException(502, "Maxio returned no site.");
    }

    /// <summary>Every non-archived product (the plans a shopper can subscribe to), paged by hand.</summary>
    private async Task<(List<SdkProduct> Products, bool Truncated)> OfferedProductsAsync(CancellationToken t)
    {
        var all = new List<SdkProduct>();
        for (var page = 1; page <= 25; page++)
        {
            var pageNo = page;
            var r = await Call("ListProducts", (o, c) => _client.Products.ListProducts(new ListProductsRequest
            {
                Page = pageNo, PerPage = PageSize, IncludeArchived = false,
            }, o, c), t);
            all.AddRange(r.Select(x => x.Product).Where(p => p != null && p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle))!);
            if (r.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    /// <summary>The handle must be one the plans list offers; a lookup by handle would only prove it exists.</summary>
    private async Task<SdkProduct> RequireOfferedPlanAsync(string handle, CancellationToken t)
    {
        var (products, truncated) = await OfferedProductsAsync(t);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        throw truncated
            ? new BillingException(502, "The plan list is incomplete; try again.")
            : new BillingException(404, $"There is no plan with handle '{handle}'.");
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle, CancellationToken t)
    {
        var r = await Call("ListProductFamilies", (o, c) => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), o, c), t);
        return r.Select(x => x.ProductFamily).FirstOrDefault(f => f?.Handle == handle);
    }

    private async Task<ProductFamily> CreateFamilyAsync(string handle, string name, CancellationToken t)
    {
        var r = await Write<ProductFamilyResponse, CreateProductFamilyError>("CreateProductFamily",
            (o, c) => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } },
            }, o, c),
            e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null, t,
            settle: async () =>
            {
                var list = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), null, t);
                return list.FirstOrDefault(x => x.ProductFamily?.Handle == handle);
            });
        return r.ProductFamily ?? throw new BillingException(502, "Maxio returned no product family.");
    }

    private async Task<SdkProduct> CreateProductAsync(string handle, string name, long cents, ProductFamily family, CancellationToken t)
    {
        var r = await Write<ProductResponse, CreateProductError>("CreateProduct",
            (o, c) => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = family.Id?.ToString(CultureInfo.InvariantCulture) ?? $"handle:{family.Handle}",
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Handle = handle,
                        Description = name,
                        PriceInCents = cents,
                        // Sent explicitly: values Maxio would otherwise fill in on its own.
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false,
                    },
                },
            }, o, c),
            e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null, t, conflictStatus: 409,
            settle: async () => await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, null, t));
        return r.Product ?? throw new BillingException(502, "Maxio returned no product.");
    }

    private async Task<CurrencyPrice?> FindCurrencyPriceAsync(int planId, int pricePointId, string code, CancellationToken t)
    {
        for (var page = 1; page <= 5; page++)
        {
            var pageNo = page;
            var r = await Call("ListProductPricePoints", (o, c) => _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
            {
                ProductId = planId, Page = pageNo, PerPage = PageSize, CurrencyPrices = true,
            }, o, c), t);
            var points = r.PricePoints ?? [];
            var match = points.FirstOrDefault(x => x.Id == pricePointId)?.CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
            if (points.Count < PageSize) return null;
        }
        throw new BillingException(502, "The plan's price points could not be fully read.");
    }

    private Task CreateCurrencyPriceAsync(int pricePointId, string code, decimal price, CancellationToken t) =>
        Write<CurrencyPricesResponse, CreateProductCurrencyPricesError>("CreateProductCurrencyPrices",
            (o, c) => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)Math.Round(price, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }],
                },
            }, o, c),
            e => e.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null, t);

    private Task UpdateCurrencyPriceAsync(int currencyPriceId, int pricePointId, decimal price, CancellationToken t) =>
        Write<CurrencyPricesResponse, UpdateProductCurrencyPricesError>("UpdateProductCurrencyPrices",
            (o, c) => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }] },
            }, o, c),
            e => e.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null ? string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null, t);

    private async Task<int> EnsureCustomerAsync(string userName, string reference, CancellationToken t)
    {
        var existing = (await FindCustomerAsync(reference, t))?.Customer?.Id;
        if (existing != null) return existing.Value;

        return await WithClaim($"cust:{reference}", "Your billing account is being created; try again.", async () =>
        {
            var again = (await FindCustomerAsync(reference, t))?.Customer?.Id;
            if (again != null) return again.Value;
            var user = await _users.FindByNameAsync(userName);
            var email = user?.Email ?? (userName.Contains('@') ? userName : null)
                ?? throw new BillingException(422, "Your account has no email address, which billing needs.");
            var r = await Write<CustomerResponse, CreateCustomerError>("CreateCustomer",
                (o, c) => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        // eShopOnWeb keeps no personal names; Maxio requires them.
                        Customer = new CreateCustomer { FirstName = email.Split('@')[0], LastName = "(eShopOnWeb)", Email = email, Reference = reference },
                    },
                }, o, c),
                e => e.TryGetCustomerErrorResponse1(out var b) && b.Errors != null ? "Maxio rejected the customer details." : null, t,
                settle: async () => await FindCustomerAsync(reference, t));
            return r.Customer?.Id ?? throw new BillingException(502, "Maxio returned no customer.");
        }, allowWait: true, t);
    }

    private async Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken t)
    {
        try
        {
            return await Call("ReadCustomerByReference",
                (o, c) => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, o, c), t,
                notFound: "none");
        }
        catch (BillingException e) when (e.StatusCode == 404 && e.Message == "none") { return null; }
    }

    // --------------------------------------------------------------- claims

    /// <summary>
    /// claim (a row whose primary key the store refuses a second time) -> work -> release.
    /// With <paramref name="allowWait"/> a loser waits for the winner to finish and then runs the work itself
    /// (the work re-reads first); otherwise a loser is refused with 409.
    /// </summary>
    private async Task<T> WithClaim<T>(string key, string conflict, Func<Task<T>> work, bool allowWait, CancellationToken t)
    {
        var attempts = allowWait ? 8 : 1;
        for (var i = 0; i < attempts; i++)
        {
            var claim = new MaxioClaim { Key = key, Value = Environment.MachineName };
            try
            {
                _db.MaxioClaims.Add(claim);
                await _db.SaveChangesAsync(t);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                if (i < attempts - 1)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), t);
                    continue;
                }
                throw new BillingException(409, conflict, ex);
            }
            try
            {
                return await work();
            }
            finally
            {
                try
                {
                    _db.MaxioClaims.Remove(claim);
                    await _db.SaveChangesAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not release claim {Key}", key);
                }
            }
        }
        throw new BillingException(409, conflict);
    }

    // -------------------------------------------------- Maxio error ladder

    private static async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer in time.");
        }
    }

    /// <summary>A read on an operation whose error is the raw error (Case B).</summary>
    private async Task<T> Call<T>(string op, Func<RequestOptions?, CancellationToken, Task<T>> call, CancellationToken t, string? notFound = null) where T : class
    {
        var started = DateTime.UtcNow;
        try
        {
            var r = await call(null, t);
            _logger.LogInformation("Maxio {Op} ok in {Ms:0} ms", op, (DateTime.UtcNow - started).TotalMilliseconds);
            return r;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404 && notFound != null)
        {
            throw new BillingException(404, notFound, ex);
        }
        catch (ApiException ex)
        {
            throw Map(op, (int)ex.StatusCode, null, 422, ex);
        }
        catch (SdkException ex) when (ex is SdkConnectionException or AuthSchemeException)
        {
            throw Unknown(op, false, ex);
        }
    }

    /// <summary>A write: never re-sent by the SDK; an unknown outcome is settled by re-reading (<paramref name="settle"/>).</summary>
    private async Task<T> Write<T, TErr>(string op, Func<RequestOptions?, CancellationToken, Task<T>> call,
        Func<TErr, string?> reason, CancellationToken t, int conflictStatus = 422, Func<Task<T?>>? settle = null)
        where T : class where TErr : ApiError
    {
        var started = DateTime.UtcNow;
        try
        {
            var r = await call(NoRetry, t);
            _logger.LogInformation("Maxio {Op} ok in {Ms:0} ms", op, (DateTime.UtcNow - started).TotalMilliseconds);
            return r;
        }
        catch (ApiException<TErr> ex)
        {
            throw Map(op, (int)ex.StatusCode, reason(ex.Error), conflictStatus, ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            if (settle != null && await TrySettle(op, settle) is { } done) return done;
            throw Unknown(op, true, ex);
        }
        catch (ApiException ex)
        {
            throw Map(op, (int)ex.StatusCode, null, conflictStatus, ex);
        }
        catch (SdkConnectionException ex)
        {
            if (settle != null && await TrySettle(op, settle) is { } done) return done;
            throw Unknown(op, true, ex);
        }
        catch (AuthSchemeException ex)
        {
            throw Unknown(op, true, ex);
        }
    }

    private async Task<T?> TrySettle<T>(string op, Func<Task<T?>> settle) where T : class
    {
        try { return await settle(); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Maxio {Op}: could not settle an unknown outcome", op);
            return null;
        }
    }

    private BillingException Unknown(string op, bool write, Exception ex)
    {
        _logger.LogError(ex, "Maxio {Op} failed without a usable answer", op);
        if (ex is SdkTimeoutException)
            return new BillingException(504, write ? "Billing did not answer in time; the change may or may not have been made." : "Billing did not answer in time.", ex);
        return new BillingException(502, write ? "Billing could not be reached cleanly; the change may or may not have been made." : "Billing is unavailable right now.", ex);
    }

    private BillingException Map(string op, int status, string? reason, int conflictStatus, Exception ex)
    {
        if (status >= 500 || status is 401 or 403 or 429)
            _logger.LogError(ex, "Maxio {Op} answered {Status}", op, status);
        else
            _logger.LogWarning("Maxio {Op} refused with {Status}: {Reason}", op, status, reason);

        return status switch
        {
            404 => new BillingException(404, "Billing could not find that.", ex),
            422 => new BillingException(conflictStatus, reason ?? "Billing rejected the request.", ex),
            400 => new BillingException(422, reason ?? "Billing rejected the request.", ex),
            429 => new BillingException(503, "Billing is busy; try again shortly.", ex),
            _ => new BillingException(502, "Billing is unavailable right now.", ex),   // our credentials, or Maxio itself
        };
    }
}
