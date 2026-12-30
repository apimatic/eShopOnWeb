using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one class that fronts the Maxio SDK: call budget, send-once writes, repeat reads,
/// striped locks and translation of every SDK failure into a <see cref="BillingException"/>.
/// </summary>
public sealed class MaxioBilling
{
    /// <summary>Every write passes this: the SDK never resends it.</summary>
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const int PerPage = 200;
    private const int MaxPages = 100;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioBilling> _log;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public MaxioBilling(MaxioAdvancedBillingClient client, ILogger<MaxioBilling> log)
    {
        _client = client;
        _log = log;
    }

    // ───────────────────────── plumbing ─────────────────────────

    private static readonly AsyncLocal<CancellationToken> _ct = new();
    private static CancellationToken Fresh() => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private static CancellationTokenSource Bounded(CancellationToken abort, bool isRead)
    {
        var cts = isRead ? CancellationTokenSource.CreateLinkedTokenSource(abort) : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        return cts;
    }

    private async Task<T> WithTurn<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    private async Task<T> Run<T>(string op, Func<Task<T>> call)
    {
        try
        {
            return await call().WaitAsync(_ct.Value);
        }
        catch (BillingException) { throw; }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException)
        {
            throw Translate(op, ex);
        }
    }

    private BillingException Translate(string op, Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var reason = Reason(api);
                if (api is ResponseDeserializationException && status is >= 200 and < 300)
                {
                    _log.LogError(ex, "Maxio {Op}: unreadable success response", op);
                    return new BillingException(502, "The billing provider returned a response that could not be processed.", true, ex);
                }
                if (status >= 500)
                {
                    _log.LogError("Maxio {Op}: provider error {Status}: {Reason}", op, status, reason);
                    return new BillingException(502, "The billing provider failed to carry out the request.", false, ex);
                }
                if (status is 401 or 403)
                {
                    _log.LogError("Maxio {Op}: credentials refused ({Status})", op, status);
                    return new BillingException(502, "The billing provider is unavailable.", false, ex);
                }
                if (status == 429)
                {
                    _log.LogWarning("Maxio {Op}: rate limited", op);
                    return new BillingException(503, "The billing provider is busy; try again shortly.", false, ex);
                }
                _log.LogWarning("Maxio {Op}: refused {Status}: {Reason}", op, status, reason);
                return new BillingException(status, $"Billing provider refused the request: {reason}", false, ex);
            case SdkTimeoutException:
            case OperationCanceledException:
                _log.LogError(ex, "Maxio {Op}: timed out", op);
                return new BillingException(504, "The billing provider did not answer in time; the outcome is unknown.", true, ex);
            case SdkConnectionException:
                _log.LogError(ex, "Maxio {Op}: unreachable", op);
                return new BillingException(502, "The billing provider is unreachable; the outcome is unknown.", true, ex);
            default:
                _log.LogError(ex, "Maxio {Op}: failed", op);
                return new BillingException(502, "The billing provider is unavailable.", false, ex);
        }
    }

    private static string Trunc(string s) => s.Length <= 500 ? s : s[..500];

    private static string Reason(ApiException a)
    {
        try
        {
            return a switch
            {
                ApiException<RawError> r => Trunc(r.Error.ReadAsString()),
                ApiException<CreateSubscriptionError> e => Body(e.Error, e.Error.TryGetErrorListResponseModel(out var m) ? m : null),
                ApiException<UpdateSubscriptionError> e => Body(e.Error, e.Error.TryGetErrorListResponseModel(out var m) ? m : null),
                ApiException<PauseSubscriptionError> e => Body(e.Error, e.Error.TryGetErrorListResponseModel(out var m) ? m : null),
                ApiException<ResumeSubscriptionError> e => Body(e.Error, e.Error.TryGetErrorListResponseModel(out var m) ? m : null),
                ApiException<ReactivateSubscriptionError> e => Body(e.Error, e.Error.TryGetErrorListResponseModel(out var m) ? m : null),
                ApiException<MigrateSubscriptionProductError> e => Body(e.Error, e.Error.TryGetErrorListResponseModel(out var m) ? m : null),
                ApiException<CreateProductError> e => Body(e.Error, e.Error.TryGetErrorListResponseModel(out var m) ? m : null),
                ApiException<CreateProductFamilyError> e => Body(e.Error, e.Error.TryGetErrorListResponseModel(out var m) ? m : null),
                ApiException<CreateCustomerError> e => Body(e.Error, e.Error.TryGetCustomerErrorResponseModel(out var m) ? m : null),
                ApiException<CreateProductCurrencyPricesError> e => Body(e.Error, e.Error.TryGetErrorArrayMapResponseModel(out var m) ? m : null),
                ApiException<UpdateProductCurrencyPricesError> e => Body(e.Error, e.Error.TryGetErrorArrayMapResponseModel(out var m) ? m : null),
                ApiException<CancelSubscriptionError> e => Body(e.Error, e.Error.TryGetCancelSubscriptionErrorResponse(out var m) ? m : null),
                _ => $"HTTP {(int)a.StatusCode}"
            };
        }
        catch (Exception)
        {
            return $"HTTP {(int)a.StatusCode}";
        }
    }

    private static string Body(ApiError e, object? typed)
    {
        if (e.TryGetRawError(out var raw)) return Trunc(raw.ReadAsString());
        return typed is null ? "no detail" : Trunc(JsonSerializer.Serialize(typed, typed.GetType()));
    }

    /// <summary>Walks a hand-paged list to its end; never returns a partial list.</summary>
    private static async Task<List<T>> Walk<T>(Func<int, Task<IReadOnlyList<T>>> page)
    {
        var all = new List<T>();
        for (var p = 1; p <= MaxPages; p++)
        {
            var items = await page(p);
            if (items.Count == 0) return all;
            all.AddRange(items);
            if (items.Count < PerPage) return all;
        }
        throw new BillingException(502, "The result is too large to read completely.");
    }

    private static bool Is(SubscriptionState? s, params SubscriptionState[] any) => s is not null && any.Any(a => s == a);

    private static bool IsLive(SubscriptionState? s) =>
        s is not null && !Is(s, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate);

    // ───────────────────────── plans ─────────────────────────

    private static PlanDto ToPlan(Product p, string? brand = null) => new(
        p.Id, p.Handle, p.Name, p.PriceInCents, p.PriceInCents is null ? null : p.PriceInCents / 100m, p.Interval,
        p.IntervalUnit?.Value, brand ?? p.ProductFamily?.Name);

    /// <summary>The one "subscribable plans" read: non-archived products that need no card.</summary>
    private async Task<List<Product>> SubscribablePlans()
    {
        var all = await Walk(async p =>
        {
            var r = await Run("ListProducts", () => _client.Products.ListProducts(
                new ListProductsRequest { Page = p, PerPage = PerPage }));
            return (IReadOnlyList<Product>)r.Select(x => x.Product).Where(x => x is not null).Select(x => x!).ToList();
        });
        return all.Where(p => p.ArchivedAt is null && p.RequireCreditCard != true && !string.IsNullOrWhiteSpace(p.Handle)).ToList();
    }

    private async Task<Product> RequireSubscribablePlan(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var plan = (await SubscribablePlans()).FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        return plan ?? throw new BillingException(404, $"Plan '{handle}' is not available for subscription.");
    }

    public async Task<IReadOnlyList<PlanDto>> ListPlans(CancellationToken abort)
    {
        using var cts = Bounded(abort, true); _ct.Value = cts.Token;
        return (await SubscribablePlans()).Select(p => ToPlan(p)).ToList();
    }

    // ───────────────────────── subscriptions ─────────────────────────

    private SubscriptionDto ToDto(Subscription s, bool? paid = null) => new(
        s.Id, s.State?.Value, s.Product?.Handle, s.Product?.Name, paid, s.BalanceInCents,
        s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);

    private async Task<Subscription> ReadSub(int id)
    {
        var r = await Run("ReadSubscription", () => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }));
        return r.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription.");
    }

    /// <summary>Reads a subscription and makes sure it belongs to the identity; missing and foreign look the same.</summary>
    private async Task<Subscription> RequireOwned(int id, string identity)
    {
        Subscription sub;
        try { sub = await ReadSub(id); }
        catch (BillingException e) when (e.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, identity, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Customer?> FindCustomer(string identity)
    {
        try
        {
            var r = await Run("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = identity }));
            return string.Equals(r.Customer?.Reference, identity, StringComparison.Ordinal) ? r.Customer : null;
        }
        catch (BillingException e) when (e.Status == 404) { return null; }
    }

    private async Task<Customer> GetOrCreateCustomer(string identity)
    {
        var existing = await FindCustomer(identity);
        if (existing is not null) return existing;
        if (!identity.Contains('@'))
            throw new BillingException(400, "The signed-in identity is not an email address, so a billing customer cannot be created.");
        var local = identity[..identity.IndexOf('@')];
        try
        {
            var r = await Run("CreateCustomer", () => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = identity,
                            Reference = identity
                        }
                    }
                }, SendOnce));
            return r.Customer ?? throw new BillingException(502, "The billing provider returned no customer.");
        }
        catch (BillingException e) when (e.Unknown || e.Status == 422)
        { _ct.Value = Fresh();
            // a repeat, a race or a dropped call: the read decides
            var again = await FindCustomer(identity);
            if (again is not null) return again;
            throw;
        }
    }

    private async Task<Subscription?> FindLiveSubscription(int customerId, string identity, string handle)
    {
        var subs = await Walk(async p =>
        {
            var r = await Run("ListSubscriptions", () => _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = p, PerPage = PerPage }));
            return (IReadOnlyList<Subscription>)r.Select(x => x.Subscription).Where(x => x is not null).Select(x => x!).ToList();
        });
        return subs.FirstOrDefault(s =>
            string.Equals(s.Customer?.Reference, identity, StringComparison.Ordinal) &&
            string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal) && IsLive(s.State));
    }

    public async Task<SubscriptionDto> Subscribe(string identity, string? planHandle, CancellationToken abort)
    {
        using var cts = Bounded(abort, false); _ct.Value = cts.Token;
        var plan = await RequireSubscribablePlan(planHandle);
        var handle = plan.Handle!;
        return await WithTurn($"subscribe|{identity}|{handle}", async () =>
        {
            var customer = await GetOrCreateCustomer(identity);
            var customerId = customer.Id ?? throw new BillingException(502, "The billing provider returned a customer without an id.");

            var existing = await FindLiveSubscription(customerId, identity, handle);
            if (existing is not null) return ToDto(existing);

            var site = (await Run("ReadSite", () => _client.Sites.ReadSite())).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            try
            {
                var r = await Run("CreateSubscription", () => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method
                            }
                        }
                    }, SendOnce));
                return ToDto(r.Subscription ?? throw new BillingException(502, "The billing provider returned no subscription."));
            }
            catch (BillingException e) when (e.Unknown)
            { _ct.Value = Fresh();
                var found = await FindLiveSubscription(customerId, identity, handle);
                if (found is not null) return ToDto(found);
                throw;
            }
        }, cts.Token);
    }

    public async Task<SubscriptionDto> GetSubscription(string identity, int id, CancellationToken abort)
    {
        using var cts = Bounded(abort, true); _ct.Value = cts.Token;
        var sub = await RequireOwned(id, identity);
        return ToDto(sub, await IsPaid(sub));
    }

    private async Task<bool> IsPaid(Subscription sub)
    {
        if (sub.BalanceInCents is null)
            throw new BillingException(502, "The billing provider did not report the subscription balance.");
        if (sub.BalanceInCents > 0) return false;
        var site = (await Run("ReadSite", () => _client.Sites.ReadSite())).Site;
        if (site?.RelationshipInvoicingEnabled == true)
        {
            var open = await Walk(async p =>
            {
                var r = await Run("ListInvoices", () => _client.Invoices.ListInvoices(
                    new ListInvoicesRequest { SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = p, PerPage = PerPage }));
                return (IReadOnlyList<Invoice>)(r.Invoices ?? new List<Invoice>());
            });
            foreach (var inv in open)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
        }
        return true;
    }

    private async Task<SubscriptionDto> Final(Subscription sub) => ToDto(sub, await IsPaid(sub));

    public async Task<SubscriptionDto> Pause(string identity, int id, CancellationToken abort)
    {
        using var cts = Bounded(abort, false); _ct.Value = cts.Token;
        return await WithTurn($"pause|{id}", async () =>
        {
            var sub = await RequireOwned(id, identity);
            if (Is(sub.State, SubscriptionState.OnHold)) return await Final(sub);
            return await StateWrite(id, s => Is(s.State, SubscriptionState.OnHold), async () =>
            {
                var r = await Run("PauseSubscription", () => _client.SubscriptionStatus.PauseSubscription(
                    new PauseSubscriptionRequest { SubscriptionId = id }, SendOnce));
                return r.Subscription;
            });
        }, cts.Token);
    }

    public async Task<SubscriptionDto> Resume(string identity, int id, CancellationToken abort)
    {
        using var cts = Bounded(abort, false); _ct.Value = cts.Token;
        return await WithTurn($"resume|{id}", async () =>
        {
            var sub = await RequireOwned(id, identity);
            if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
                return await Final(sub);
            if (!Is(sub.State, SubscriptionState.OnHold))
                throw new BillingException(409, $"The subscription is {sub.State?.Value}; only a paused subscription can be resumed (use restart for a cancelled one).");
            return await StateWrite(id,
                s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure),
                async () =>
                {
                    var r = await Run("ResumeSubscription", () => _client.SubscriptionStatus.ResumeSubscription(
                        new ResumeSubscriptionRequest { SubscriptionId = id }, SendOnce));
                    return r.Subscription;
                });
        }, cts.Token);
    }

    public async Task<SubscriptionDto> Cancel(string identity, int id, CancellationToken abort)
    {
        using var cts = Bounded(abort, false); _ct.Value = cts.Token;
        return await WithTurn($"cancel|{id}", async () =>
        {
            var sub = await RequireOwned(id, identity);
            if (Is(sub.State, SubscriptionState.Canceled)) return await Final(sub);
            return await StateWrite(id, s => Is(s.State, SubscriptionState.Canceled), async () =>
            {
                var r = await Run("CancelSubscription", () => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = id }, SendOnce));
                return r.Subscription;
            });
        }, cts.Token);
    }

    public async Task<SubscriptionDto> Restart(string identity, int id, CancellationToken abort)
    {
        using var cts = Bounded(abort, false); _ct.Value = cts.Token;
        return await WithTurn($"restart|{id}", async () =>
        {
            var sub = await RequireOwned(id, identity);
            if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing)) return await Final(sub);
            if (Is(sub.State, SubscriptionState.OnHold))
                throw new BillingException(409, "The subscription is paused; use resume.");
            return await StateWrite(id, s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing), async () =>
            {
                var r = await Run("ReactivateSubscription", () => _client.SubscriptionStatus.ReactivateSubscription(
                    new ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) }
                    }, SendOnce));
                return r.Subscription;
            });
        }, cts.Token);
    }

    /// <summary>Sends a state-moving write once; after a dropped call, reads the record to see whether it took effect.</summary>
    private async Task<SubscriptionDto> StateWrite(int id, Func<Subscription, bool> reached, Func<Task<Subscription?>> write)
    {
        try
        {
            var s = await write() ?? throw new BillingException(502, "The billing provider returned no subscription.");
            return await Final(s);
        }
        catch (BillingException e) when (e.Unknown)
        { _ct.Value = Fresh();
            var now = await ReadSubFresh(id);
            if (now is not null && reached(now)) return await Final(now);
            throw;
        }
    }

    private async Task<Subscription?> ReadSubFresh(int id)
    {
        try { return await ReadSub(id); } catch (BillingException) { return null; }
    }

    public async Task<SubscriptionDto> Switch(string identity, int id, string? planHandle, CancellationToken abort)
    {
        using var cts = Bounded(abort, false); _ct.Value = cts.Token;
        var plan = await RequireSubscribablePlan(planHandle);
        var handle = plan.Handle!;
        return await WithTurn($"switch|{id}", async () =>
        {
            var sub = await RequireOwned(id, identity);
            if (string.Equals(sub.Product?.Handle, handle, StringComparison.Ordinal)) return await Final(sub);
            return await StateWrite(id, s => string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal), async () =>
            {
                if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
                {
                    var m = await Run("MigrateSubscriptionProduct", () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                            }
                        }, SendOnce));
                    return m.Subscription;
                }
                var u = await Run("UpdateSubscription", () => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                    }, SendOnce));
                return u.Subscription;
            });
        }, cts.Token);
    }

    // ───────────────────────── usage ─────────────────────────

    public async Task<UsageDto> Usage(string identity, int id, string? date, CancellationToken abort)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        using var cts = Bounded(abort, true); _ct.Value = cts.Token;
        await RequireOwned(id, identity);

        var comps = (await Run("ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id })))
            .Select(c => c.Component).Where(c => c is not null && c.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent)
            .Select(c => c!).ToList();

        var since = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero);
        var until = since.AddDays(1); // until_date is inclusive of midnight; rows are filtered to the day below
        var result = new List<ComponentUsageDto>();
        foreach (var comp in comps)
        {
            var rows = await Walk(async p =>
            {
                var r = await Run("ListUsages", () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdCloneComponentPricePoint.Int(comp.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PerPage
                }));
                return (IReadOnlyList<Usage>)r.Select(x => x.Usage).Where(x => x is not null).Select(x => x!).ToList();
            });
            var entries = rows.Where(u => u.CreatedAt is not null && u.CreatedAt.Value.Date == day.Date)
                .Select(u => new UsageEntryDto(u.Id, u.CreatedAt, u.Memo, Qty(u.Quantity))).ToList();
            result.Add(new ComponentUsageDto(comp.ComponentId, comp.ComponentHandle, comp.Name, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }

    private static decimal Qty(QuantityAllocationPreviewItem? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ───────────────────────── staff: plans ─────────────────────────

    public async Task<PlanDto> AddPlan(AddPlanRequest req, IReadOnlyList<CatalogBrand> brands, CancellationToken abort)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.Price is null || req.Price < 0) throw new BillingException(400, "price must be a non-negative monthly price.");
        var cents = req.Price.Value * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "price may have at most two decimals.");
        CatalogBrand? brand = req.BrandId is not null
            ? brands.FirstOrDefault(b => b.Id == req.BrandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null)
            throw new BillingException(400, "brand must be one of the brands in the shop's catalog.");

        using var cts = Bounded(abort, false); _ct.Value = cts.Token;
        var familyId = await FindOrCreateFamily(brand.Brand);
        var priceInCents = (long)cents;
        var newHandle = MakeHandle(req.Name);
        try
        {
            var r = await Run("CreateProduct", () => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = req.Name.Trim(),
                        Description = req.Name.Trim(),
                        PriceInCents = priceInCents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false,
                        Handle = newHandle
                    }
                }
            }, SendOnce));
            return ToPlan(r.Product ?? throw new BillingException(502, "The billing provider returned no plan."), brand.Brand);
        }
        catch (BillingException e) when (e.Unknown)
        { _ct.Value = Fresh();
            var found = (await SubscribablePlans()).FirstOrDefault(p =>
                p.Handle == newHandle && p.PriceInCents == priceInCents && p.ProductFamily?.Id == familyId);
            if (found is not null) return ToPlan(found, brand.Brand);
            throw;
        }
    }

    /// <summary>Maxio does not generate a product handle on create, so the app supplies one.</summary>
    private static string MakeHandle(string name)
    {
        var slug = new string(name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : (char)45).ToArray()).Trim((char)45);
        if (slug.Length > 40) slug = slug[..40];
        return $"{(slug.Length == 0 ? "plan" : slug)}-{Guid.NewGuid().ToString("N")[..8]}";
    }

    private async Task<int> FindOrCreateFamily(string brandName)
    {
        async Task<int?> Find()
        {
            var list = await Run("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest()));
            return list.Select(x => x.ProductFamily).FirstOrDefault(f => f is not null && f.ArchivedAt is null &&
                string.Equals(f.Name, brandName, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        var id = await Find();
        if (id is not null) return id.Value;
        try
        {
            var r = await Run("CreateProductFamily", () => _client.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName } }
                }, SendOnce));
            return r.ProductFamily?.Id ?? throw new BillingException(502, "The billing provider returned no product family.");
        }
        catch (BillingException e) when (e.Unknown || e.Status == 422)
        { _ct.Value = Fresh();
            id = await Find();
            if (id is not null) return id.Value;
            throw;
        }
    }

    public async Task<IReadOnlyList<CurrencyPriceDto>> PriceInCurrency(int planId, CurrencyPriceRequest req, CancellationToken abort)
    {
        if (string.IsNullOrWhiteSpace(req.Currency) || req.Currency.Trim().Length != 3)
            throw new BillingException(400, "currency must be a three-letter currency code.");
        if (req.Price is null || req.Price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        using var cts = Bounded(abort, false); _ct.Value = cts.Token;
        Product? product;
        try { product = (await Run("ReadProduct", () => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }))).Product; }
        catch (BillingException e) when (e.Status == 404) { throw new BillingException(404, "Plan not found."); }
        if (product is null || product.ArchivedAt is not null) throw new BillingException(404, "Plan not found.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        var site = (await Run("ReadSite", () => _client.Sites.ReadSite())).Site;
        var defined = new List<string>();
        if (site?.Currency is not null) defined.Add(site.Currency);
        if (site?.NonPrimaryCurrencies is not null) defined.AddRange(site.NonPrimaryCurrencies);
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{currency} is the billing site's primary currency; change the plan's own price instead.");
        if (!defined.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"Currency {currency} is not enabled for this billing site.");

        return await WithTurn($"currency|{planId}|{currency}", async () =>
        {
            async Task<IReadOnlyList<MaxioAdvancedBilling.Models.CurrencyPrice>> Existing()
            {
                var pp = (await Run("ReadProductPricePoint", () => _client.ProductPricePoints.ReadProductPricePoint(
                    new ReadProductPricePointRequest
                    {
                        ProductId = ProductId.Int(planId),
                        PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
                        CurrencyPrices = true
                    }))).PricePoint;
                return pp?.CurrencyPrices ?? new List<MaxioAdvancedBilling.Models.CurrencyPrice>();
            }

            static bool Same(MaxioAdvancedBilling.Models.CurrencyPrice c, string cur, decimal price) =>
                string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase) && c.Price is not null && (decimal)c.Price.Value == price;
            static IReadOnlyList<CurrencyPriceDto> Dto(IEnumerable<MaxioAdvancedBilling.Models.CurrencyPrice> l) =>
                l.Select(c => new CurrencyPriceDto(c.Id, c.Currency, c.Price is null ? null : (decimal)c.Price.Value, c.FormattedPrice)).ToList();

            var current = await Existing();
            if (current.Any(c => Same(c, currency, req.Price.Value))) return Dto(current);
            var prior = current.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

            try
            {
                async Task<IReadOnlyList<MaxioAdvancedBilling.Models.CurrencyPrice>> UpdateTo(int currencyPriceId)
                {
                    var u = await Run("UpdateProductCurrencyPrices", () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)req.Price.Value } }
                            }
                        }, SendOnce));
                    return u.CurrencyPrices ?? new List<MaxioAdvancedBilling.Models.CurrencyPrice>();
                }

                if (prior?.Id is not null) return Dto(await UpdateTo(prior.Id.Value));

                // create takes a whole number; an exact fractional price is then set with the update call
                var c = await Run("CreateProductCurrencyPrices", () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice
                                {
                                    Currency = currency,
                                    Price = (int)Math.Round(req.Price.Value, MidpointRounding.AwayFromZero),
                                    Role = CurrencyPriceRole.Baseline
                                }
                            }
                        }
                    }, SendOnce));
                var created = c.CurrencyPrices ?? new List<MaxioAdvancedBilling.Models.CurrencyPrice>();
                if (req.Price.Value != decimal.Truncate(req.Price.Value))
                {
                    var newId = created.FirstOrDefault(x => string.Equals(x.Currency, currency, StringComparison.OrdinalIgnoreCase))?.Id;
                    if (newId is not null) return Dto(await UpdateTo(newId.Value));
                }
                return Dto(created);
            }
            catch (BillingException e) when (e.Unknown)
            { _ct.Value = Fresh();
                var after = await Existing();
                if (after.Any(c => Same(c, currency, req.Price.Value))) return Dto(after);
                throw;
            }
        }, cts.Token);
    }

    // ───────────────────────── staff: next billing date ─────────────────────────

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken abort)
    {
        DateTimeOffset when;
        if (string.IsNullOrWhiteSpace(date)) throw new BillingException(400, "date is required.");
        if (DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            when = new DateTimeOffset(d.Year, d.Month, d.Day, 12, 0, 0, TimeSpan.Zero);
        else if (!DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out when))
            throw new BillingException(400, "date must be YYYY-MM-DD or an ISO-8601 timestamp.");
        if (when <= DateTimeOffset.UtcNow) throw new BillingException(400, "date must be in the future.");

        using var cts = Bounded(abort, false); _ct.Value = cts.Token;
        return await WithTurn($"nextbilling|{id}", async () =>
        {
            Subscription sub;
            try { sub = await ReadSub(id); }
            catch (BillingException e) when (e.Status == 404) { throw new BillingException(404, "Subscription not found."); }
            if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
                throw new BillingException(409, $"The subscription is {sub.State?.Value}; only a running subscription can be given a billing date.");
            if (sub.CurrentPeriodEndsAt is not null && sub.CurrentPeriodEndsAt.Value.ToUniversalTime() == when.ToUniversalTime())
                return ToDto(sub);
            try
            {
                await Run("UpdateSubscription", () => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } }
                    }, SendOnce));
            }
            catch (BillingException e) when (e.Unknown)
            { _ct.Value = Fresh();
                var after = await ReadSubFresh(id);
                if (after?.CurrentPeriodEndsAt is not null && after.CurrentPeriodEndsAt.Value.ToUniversalTime() == when.ToUniversalTime())
                    return ToDto(after);
                throw;
            }
            return ToDto(await ReadSub(id));
        }, cts.Token);
    }
}
