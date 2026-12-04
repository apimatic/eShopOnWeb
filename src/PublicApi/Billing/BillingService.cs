using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Subscription billing on top of Maxio (system of record). Shopper identity always comes from the JWT.</summary>
public class BillingService
{
    private const string FamilyKey = "eshop-plans";
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, ILogger<BillingService> log)
    {
        _client = client;
        _db = db;
        _log = log;
    }

    private Task<T> Run<T>(Func<CancellationToken, Task<T>> call) => MaxioCall.Run(_log, call);

    private Task<T> Run<T, TE>(Func<CancellationToken, Task<T>> call, Func<TE, string?> typed) where TE : ApiError
        => MaxioCall.Run(_log, call, typed);

    /// <summary>The shopper is whoever the JWT says; an anonymous caller never reaches here ([Authorize]).</summary>
    public static string Shopper(Microsoft.AspNetCore.Http.HttpContext http) =>
        http.User.Identity?.Name is { Length: > 0 } n ? n : throw new BillingException(401, "Sign in first.");

    private static string St(SubscriptionState? s) => s?.ToString() ?? "";

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    // ---------------------------------------------------------------- plans

    private async Task<List<Product>> OfferedProducts()
    {
        var all = new List<Product>();
        for (var page = 1; page <= 20; page++)
        {
            var p = page;
            var batch = await Run(ct => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = 200 }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(x => x.ArchivedAt is null));
            if (batch.Count < 200) break;
        }
        return all;
    }

    public async Task<IReadOnlyList<PlanDto>> ListPlans()
    {
        var products = await OfferedProducts();
        var locals = await _db.MaxioPlans.AsNoTracking().ToDictionaryAsync(p => p.Handle);
        var result = new List<PlanDto>();
        foreach (var p in products.Where(x => x.Handle != null && x.Id != null))
        {
            locals.TryGetValue(p.Handle!, out var local);
            var prices = new List<CurrencyPriceDto>();
            if (p.DefaultProductPricePointId is int pp)
            {
                var pid = p.Id!.Value;
                var resp = await Run(ct => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = pid,
                    PricePointId = pp,
                    CurrencyPrices = true,
                }, cancellationToken: ct));
                prices = (resp.PricePoint.CurrencyPrices ?? [])
                    .Where(c => c.Currency != null && c.Price != null)
                    .Select(c => new CurrencyPriceDto(c.Currency!, (decimal)c.Price!.Value)).ToList();
            }
            result.Add(new PlanDto(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m,
                local?.BrandId, local?.BrandName, prices));
        }
        return result;
    }

    private async Task<Product> OfferedPlan(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var match = (await OfferedProducts()).FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return match ?? throw new BillingException(404, $"There is no plan '{handle}' on offer.");
    }

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> Subscribe(string shopper, string? planHandle)
    {
        var plan = await OfferedPlan(planHandle);
        var handle = plan.Handle!;

        while (!await TryClaimSubscription(shopper, handle))
        {
            // Someone (a double click, a retry) holds the claim: wait for its result and answer with it.
            var id = await WaitFor(async () =>
            {
                var row = await _db.MaxioSubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Shopper == shopper && c.PlanHandle == handle);
                return row is null ? (true, (int?)null) : (row.MaxioSubscriptionId is null ? (false, null) : (true, row.MaxioSubscriptionId));
            });
            if (id is not null) return await Page(await ReadSub(id.Value));
            // The first call was refused and released its claim: loop and take it.
        }

        try
        {
            var customerId = await EnsureCustomer(shopper);
            var site = await Run(ct => _client.Sites.ReadSite(cancellationToken: ct));
            // No card details are taken, so the subscription is billed by invoice.
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            Subscription created;
            try
            {
                created = (await Run<SubscriptionResponse, CreateSubscriptionError>(ct => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                            }
                        }
                    }, cancellationToken: ct), e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l) : null)).Subscription;
            }
            catch (BillingException ex) when (ex.OutcomeUnknown)
            {
                // The connection failed after Maxio may have acted: look for the subscription before giving up.
                var found = await FindSubscription(customerId, handle);
                if (found is null) throw;
                created = found;
            }
            var subId = created.Id!.Value;
            await SetClaimId(shopper, handle, subId);
            return await Page(await ReadSub(subId));
        }
        catch
        {
            await ReleaseClaim(shopper, handle);
            throw;
        }
    }

    private async Task<Subscription?> FindSubscription(int customerId, string handle)
    {
        var subs = await Run(ct => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return subs.Select(s => s.Subscription)
            .Where(s => s.Product?.Handle == handle && St(s.State) != "canceled")
            .OrderByDescending(s => s.CreatedAt).FirstOrDefault();
    }

    private async Task<bool> TryClaimSubscription(string shopper, string handle)
    {
        try
        {
            _db.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim { Shopper = shopper, PlanHandle = handle });
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task SetClaimId(string shopper, string handle, int id)
    {
        var row = await _db.MaxioSubscriptionClaims.FirstAsync(c => c.Shopper == shopper && c.PlanHandle == handle);
        row.MaxioSubscriptionId = id;
        await _db.SaveChangesAsync();
    }

    private async Task ReleaseClaim(string shopper, string handle)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(c => c.Shopper == shopper && c.PlanHandle == handle && c.MaxioSubscriptionId == null);
        if (row is null) return;
        _db.MaxioSubscriptionClaims.Remove(row);
        await _db.SaveChangesAsync();
    }

    /// <summary>Polls until the first claimant settles. Returns the value; throws 409 "in progress" when the budget runs out.</summary>
    private static async Task<T?> WaitFor<T>(Func<Task<(bool Done, T? Value)>> read)
    {
        var until = DateTime.UtcNow + SettleBudget;
        while (true)
        {
            var (done, value) = await read();
            if (done) return value;
            if (DateTime.UtcNow > until) throw new BillingException(409, "The same request is still in progress; try again shortly.");
            await Task.Delay(150);
        }
    }

    private async Task<int> EnsureCustomer(string shopper)
    {
        while (true)
        {
            try
            {
                _db.MaxioShopperCustomers.Add(new MaxioShopperCustomer { Shopper = shopper });
                await _db.SaveChangesAsync();
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.ChangeTracker.Clear();
                var id = await WaitFor(async () =>
                {
                    var row = await _db.MaxioShopperCustomers.AsNoTracking().FirstOrDefaultAsync(c => c.Shopper == shopper);
                    return row is null ? (true, (int?)null) : (row.MaxioCustomerId is null ? (false, null) : (true, row.MaxioCustomerId));
                });
                if (id is not null) return id.Value;
                continue; // the first creator was refused and released its claim
            }

            try
            {
                int? customerId = null;
                try
                {
                    var existing = await Run(ct => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
                    customerId = existing.Customer.Id;
                }
                catch (BillingException ex) when (ex.StatusCode == 404) { }

                if (customerId is null)
                {
                    var local = shopper.Contains('@') ? shopper[..shopper.IndexOf('@')] : shopper;
                    var email = shopper.Contains('@') ? shopper : shopper + "@example.invalid";
                    try
                    {
                        var created = await Run<CustomerResponse, CreateCustomerError>(ct => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = shopper }
                            }
                        }, cancellationToken: ct), e => null);
                        customerId = created.Customer.Id;
                    }
                    catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
                    {
                        // Maybe it exists after all: re-read by the same reference; an empty re-read is the failure.
                        var again = await Run(ct => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
                        customerId = again.Customer.Id;
                    }
                }

                var row = await _db.MaxioShopperCustomers.FirstAsync(c => c.Shopper == shopper);
                row.MaxioCustomerId = customerId;
                await _db.SaveChangesAsync();
                return customerId!.Value;
            }
            catch
            {
                _db.ChangeTracker.Clear();
                var row = await _db.MaxioShopperCustomers.FirstOrDefaultAsync(c => c.Shopper == shopper && c.MaxioCustomerId == null);
                if (row is not null) { _db.MaxioShopperCustomers.Remove(row); await _db.SaveChangesAsync(); }
                throw;
            }
        }
    }

    // ---------------------------------------------------------------- read

    private async Task<Subscription> ReadSub(int id) =>
        (await Run(ct => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;

    /// <summary>The subscription, only if it belongs to the shopper; anyone else's is reported as not found.</summary>
    private async Task<Subscription> Owned(string shopper, int id)
    {
        Subscription sub;
        try { sub = await ReadSub(id); }
        catch (BillingException ex) when (ex.StatusCode is 404 or 400) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionDto> Page(Subscription s)
    {
        var owed = s.BalanceInCents ?? 0;
        var paid = owed <= 0;
        var complete = true;
        var site = await Run(ct => _client.Sites.ReadSite(cancellationToken: ct));
        if (paid && site.Site.RelationshipInvoicingEnabled == true && s.Id is int sid)
        {
            // On invoice-based sites the balance can be zero while an invoice is still open.
            for (var page = 1; paid; page++)
            {
                var p = page;
                var resp = await Run(ct => _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = sid, Page = p, PerPage = 200 }, cancellationToken: ct));
                foreach (var inv in resp.Invoices)
                {
                    var status = inv.Status?.ToString();
                    if (status is "open" or "pending" or "processing"
                        && decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                        paid = false;
                }
                if (resp.Invoices.Count < 200) break;
                if (page >= 10) { complete = false; break; }
            }
        }
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle ?? "", s.Product?.Name ?? "", St(s.State), paid,
            Math.Max(owed, 0) / 100m, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt, complete);
    }

    public async Task<SubscriptionDto> Get(string shopper, int id) => await Page(await Owned(shopper, id));

    // ---------------------------------------------------------------- state changes

    private static string? CurrencyErr(ErrorArrayMapResponse1? m) =>
        m?.Errors is null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private Task<SubscriptionResponse> Pause(int id) => Run<SubscriptionResponse, PauseSubscriptionError>(ct => _client.SubscriptionStatus.PauseSubscription(
        new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest { Hold = new AutoResume() } }, cancellationToken: ct),
        e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l) : null);

    private Task<SubscriptionResponse> Resume(int id) => Run<SubscriptionResponse, ResumeSubscriptionError>(ct => _client.SubscriptionStatus.ResumeSubscription(
        new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
        e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l) : null);

    private Task<SubscriptionResponse> Reactivate(int id) => Run<SubscriptionResponse, ReactivateSubscriptionError>(ct => _client.SubscriptionStatus.ReactivateSubscription(
        new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true }
        }, cancellationToken: ct),
        e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l) : null);

    /// <summary>Runs a state-changing write; if the connection fails after Maxio may have acted, answers from what a re-read shows.</summary>
    private async Task<Subscription> Settle(int id, Func<Task> write, Func<Subscription, bool> reached)
    {
        try
        {
            await write();
            return await ReadSub(id);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var now = await ReadSub(id);
            if (reached(now)) return now;
            throw;
        }
    }

    private static bool IsHold(Subscription s) => St(s.State) is "on_hold" or "paused";

    public async Task<SubscriptionDto> PauseSubscription(string shopper, int id)
    {
        var s = await Owned(shopper, id);
        if (IsHold(s)) return await Page(s);
        var state = St(s.State);
        if (state is "canceled" or "expired")
            throw new BillingException(409, "A cancelled subscription has nothing to pause; restart it first.");
        s = await Settle(id, () => Pause(id), IsHold);
        return await Page(s);
    }

    public async Task<SubscriptionDto> ResumeSubscription(string shopper, int id)
    {
        var s = await Owned(shopper, id);
        var state = St(s.State);
        if (state is "active" or "trialing") return await Page(s);
        if (!IsHold(s))
            throw new BillingException(409, state is "canceled" or "expired"
                ? "The subscription is cancelled, not paused; restart it instead."
                : $"The subscription is {state}, not paused.");
        s = await Settle(id, () => Resume(id), x => !IsHold(x));
        return await Page(s);
    }

    public async Task<SubscriptionDto> CancelSubscription(string shopper, int id)
    {
        var s = await Owned(shopper, id);
        if (St(s.State) == "canceled") return await Page(s);
        s = await Settle(id, () => Run<bool, CancelSubscriptionError>(async ct =>
        {
            await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() }
            }, new RequestOptions { MaxRetries = 0 }, ct);
            return true;
        }, e => null), x => St(x.State) == "canceled");
        return await Page(s);
    }

    public async Task<SubscriptionDto> RestartSubscription(string shopper, int id)
    {
        var s = await Owned(shopper, id);
        var state = St(s.State);
        if (state is "active" or "trialing") throw new BillingException(409, "The subscription is not cancelled.");
        if (IsHold(s)) throw new BillingException(409, "The subscription is paused; resume it instead.");
        if (state is not ("canceled" or "unpaid" or "trial_ended"))
            throw new BillingException(409, $"A subscription in state '{state}' cannot be restarted.");
        s = await Settle(id, () => Reactivate(id), x => St(x.State) is "active" or "trialing");
        return await Page(s);
    }

    // ---------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchPlan(string shopper, int id, string? planHandle)
    {
        var plan = await OfferedPlan(planHandle);
        var target = plan.Handle!;
        var s = await Owned(shopper, id);
        if (s.Product?.Handle == target) throw new BillingException(409, "The subscription is already on that plan.");

        // One subscription per plan per shopper: moving onto a plan the shopper already holds would make two.
        var held = await _db.MaxioSubscriptionClaims.AsNoTracking().AnyAsync(c => c.Shopper == shopper && c.PlanHandle == target);
        if (held) throw new BillingException(409, "You already have a subscription to that plan.");

        var wasHeld = IsHold(s);
        if (wasHeld) await Settle(id, () => Resume(id), x => !IsHold(x));
        var state = St((await ReadSub(id)).State);

        Task Migrate(bool preservePeriod) => Run<SubscriptionResponse, MigrateSubscriptionProductError>(ct => _client.SubscriptionProducts.MigrateSubscriptionProduct(
            new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = target, PreservePeriod = preservePeriod }
                }
            }, cancellationToken: ct), e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l) : null);

        Task Update() => Run<SubscriptionResponse, UpdateSubscriptionError>(ct => _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } }
            }, cancellationToken: ct), e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l) : null);

        Subscription after;
        if (state is "active" or "trialing")
        {
            after = await Settle(id, async () =>
            {
                try { await Migrate(true); }
                catch (BillingException ex) when (ex.StatusCode == 422) { await Migrate(false); }
            }, x => x.Product?.Handle == target);
        }
        else
        {
            // Migration accepts only active/trialing subscriptions; other states (cancelled, past due...) change product in place.
            after = await Settle(id, Update, x => x.Product?.Handle == target);
        }

        if (after.Product?.Handle != target)
            throw new BillingException(409, "Maxio did not move the subscription onto the new plan.");

        if (wasHeld && !IsHold(after)) after = await Settle(id, () => Pause(id), IsHold);

        // Keep the one-claim-per-plan record in step with the subscription's plan.
        _db.ChangeTracker.Clear();
        var claim = await _db.MaxioSubscriptionClaims.FirstOrDefaultAsync(c => c.Shopper == shopper && c.MaxioSubscriptionId == id);
        if (claim is not null)
        {
            _db.MaxioSubscriptionClaims.Remove(claim);
            _db.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim { Shopper = shopper, PlanHandle = target, MaxioSubscriptionId = id });
            await _db.SaveChangesAsync();
        }
        return await Page(after);
    }

    // ---------------------------------------------------------------- usage

    public async Task<DayUsageDto> Usage(string shopper, int id, string? date)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        await Owned(shopper, id);

        var components = await Run(ct => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var since = new DateTimeOffset(day, TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsageDto>();
        foreach (var c in components.Select(x => x.Component).Where(x => x.Kind == ComponentKind.MeteredComponent && x.ComponentId != null))
        {
            var cid = c.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            var truncated = false;
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                var p = page;
                var batch = await Run(ct => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = cid,
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = 200,
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    var q = "0";
                    if (u.Quantity is not null)
                        q = u.Quantity.TryGetString(out var qs) ? qs : (u.Quantity.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture) : "0");
                    if (decimal.TryParse(q, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) total += qd;
                    entries.Add(new UsageEntryDto(u.Id, q, u.CreatedAt, u.Memo));
                }
                if (batch.Count < 200) break;
                if (page >= 50) { truncated = true; break; }
            }
            result.Add(new ComponentUsageDto(cid, c.Name ?? "", c.UnitName, total, truncated, entries));
        }
        return new DayUsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "site", result);
    }

    // ---------------------------------------------------------------- admin

    public async Task<PlanDto> CreatePlan(string? name, decimal? price, int? brandId)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price is null || price < 0) throw new BillingException(400, "monthlyPrice is required and cannot be negative.");
        if (brandId is null) throw new BillingException(400, "brandId is required.");
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == brandId);
        if (brand is null) throw new BillingException(400, $"Brand {brandId} is not in the catalog.");
        var cents = (long)Math.Round(price.Value * 100m, MidpointRounding.AwayFromZero);
        var handle = Slug(name);

        while (true)
        {
            try
            {
                _db.MaxioPlans.Add(new MaxioPlan { Handle = handle, Name = name.Trim(), BrandId = brand.Id, BrandName = brand.Brand, PriceInCents = cents });
                await _db.SaveChangesAsync();
                break;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.ChangeTracker.Clear();
                var row = await WaitFor(async () =>
                {
                    var r = await _db.MaxioPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Handle == handle);
                    return r is null ? (true, (MaxioPlan?)null) : (r.MaxioProductId is null ? (false, null) : (true, r));
                });
                if (row is null) continue; // the first creator was refused and released its claim
                if (row.BrandId != brand.Id || row.PriceInCents != cents || row.Name != name.Trim())
                    throw new BillingException(409, $"A plan with handle '{handle}' already exists with different details.");
                return ToDto(row);
            }
        }

        try
        {
            var familyId = await EnsureFamily();
            Product product;
            try
            {
                product = (await Run<ProductResponse, CreateProductError>(ct => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        }
                    }
                }, cancellationToken: ct), e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l) : null)).Product;
            }
            catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
            {
                // It may exist already (another instance, or the write landed): re-read by handle.
                var found = await Run(ct => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
                product = found.Product;
            }

            var row = await _db.MaxioPlans.FirstAsync(p => p.Handle == handle);
            row.MaxioProductId = product.Id;
            row.DefaultPricePointId = product.DefaultProductPricePointId;
            await _db.SaveChangesAsync();
            return ToDto(row);
        }
        catch
        {
            _db.ChangeTracker.Clear();
            var row = await _db.MaxioPlans.FirstOrDefaultAsync(p => p.Handle == handle && p.MaxioProductId == null);
            if (row is not null) { _db.MaxioPlans.Remove(row); await _db.SaveChangesAsync(); }
            throw;
        }
    }

    private static PlanDto ToDto(MaxioPlan row) =>
        new(row.MaxioProductId ?? 0, row.Handle, row.Name, row.PriceInCents / 100m, row.BrandId, row.BrandName, []);

    private async Task<int> EnsureFamily()
    {
        while (true)
        {
            try
            {
                _db.MaxioFamilyClaims.Add(new MaxioFamilyClaim { Key = FamilyKey });
                await _db.SaveChangesAsync();
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.ChangeTracker.Clear();
                var id = await WaitFor(async () =>
                {
                    var r = await _db.MaxioFamilyClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == FamilyKey);
                    return r is null ? (true, (int?)null) : (r.MaxioProductFamilyId is null ? (false, null) : (true, r.MaxioProductFamilyId));
                });
                if (id is not null) return id.Value;
                continue;
            }

            try
            {
                var families = await Run(ct => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
                int? fid = families.Select(f => f.ProductFamily).FirstOrDefault(f => f.Handle == FamilyKey)?.Id;
                if (fid is null)
                {
                    try
                    {
                        var created = await Run<ProductFamilyResponse, CreateProductFamilyError>(ct => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = "eShop plans", Handle = FamilyKey } }
                        }, cancellationToken: ct), e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l) : null);
                        fid = created.ProductFamily.Id;
                    }
                    catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
                    {
                        var again = await Run(ct => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
                        fid = again.Select(f => f.ProductFamily).FirstOrDefault(f => f.Handle == FamilyKey)?.Id ?? throw ex;
                    }
                }
                var row = await _db.MaxioFamilyClaims.FirstAsync(c => c.Key == FamilyKey);
                row.MaxioProductFamilyId = fid;
                await _db.SaveChangesAsync();
                return fid!.Value;
            }
            catch
            {
                _db.ChangeTracker.Clear();
                var row = await _db.MaxioFamilyClaims.FirstOrDefaultAsync(c => c.Key == FamilyKey && c.MaxioProductFamilyId == null);
                if (row is not null) { _db.MaxioFamilyClaims.Remove(row); await _db.SaveChangesAsync(); }
                throw;
            }
        }
    }

    public async Task<IReadOnlyList<CurrencyPriceDto>> SetCurrencyPrice(int planId, string? currency, decimal? price)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price is null || price < 0) throw new BillingException(400, "price is required and cannot be negative.");
        currency = currency.Trim().ToUpperInvariant();

        var product = (await Run(ct => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        if (product.ArchivedAt is not null || product.DefaultProductPricePointId is not int pricePointId)
            throw new BillingException(404, "That plan is not on offer.");

        var site = (await Run(ct => _client.Sites.ReadSite(cancellationToken: ct))).Site;
                if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the plan's own currency; its price is the monthly price.");
        // A currency missing from the site's list is still sent: Maxio is the authority and its refusal carries the reason.

        async Task<IReadOnlyList<CurrencyPrice>> Read() =>
            (await Run(ct => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: ct))).PricePoint.CurrencyPrices ?? [];

        Task UpdatePrice(int currencyPriceId) =>
            Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(ct => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price.Value }] }
                }, cancellationToken: ct), e => CurrencyErr(e.TryGetErrorArrayMapResponse1(out var m) ? m : null));

        var current = await Read();
        var existing = current.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        if (existing?.Id is int existingId)
        {
            await UpdatePrice(existingId);
        }
        else
        {
            try
            {
                await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(ct => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Round(price.Value, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: ct), e => CurrencyErr(e.TryGetErrorArrayMapResponse1(out var m) ? m : null));
            }
            catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
            {
                // It may exist now: re-read; only an empty re-read is a failure.
                var reread = (await Read()).FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (reread?.Id is null) throw;
            }
            // Create takes whole units; set the exact value afterwards.
            var after = (await Read()).FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (after?.Id is int newId && Math.Abs((after.Price ?? 0) - (double)price.Value) > 0.0001)
                await UpdatePrice(newId);
        }

        return (await Read()).Where(c => c.Currency != null && c.Price != null)
            .Select(c => new CurrencyPriceDto(c.Currency!, (decimal)c.Price!.Value)).ToList();
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date)
    {
        if (string.IsNullOrWhiteSpace(date)) throw new BillingException(400, "date is required.");
        Subscription s;
        try { s = await ReadSub(id); }
        catch (BillingException ex) when (ex.StatusCode is 404 or 400) { throw new BillingException(404, "Subscription not found."); }

        if (!DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
            throw new BillingException(400, "date must be a calendar date such as 2027-01-15.");
        if (!date.Contains('T'))
        {
            var tod = (s.CurrentPeriodEndsAt ?? s.NextAssessmentAt ?? DateTimeOffset.UtcNow).UtcDateTime.TimeOfDay;
            when = new DateTimeOffset(when.UtcDateTime.Date + tod, TimeSpan.Zero);
        }
        if (when <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");

        var state = St(s.State);
        if (state is "expired" or "pending" or "awaiting_signup" or "failed_to_create")
            throw new BillingException(409, $"A subscription in state '{state}' cannot be billed again.");
        // A held or cancelled subscription is never billed: bring it back to billing first.
        if (IsHold(s)) await Settle(id, () => Resume(id), x => !IsHold(x));
        else if (state is "canceled" or "unpaid" or "trial_ended") await Settle(id, () => Reactivate(id), x => St(x.State) is "active" or "trialing");

        var updated = await Settle(id, () => Run<SubscriptionResponse, UpdateSubscriptionError>(ct => _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } }
            }, cancellationToken: ct), e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l) : null),
            x => x.NextAssessmentAt is { } a && Math.Abs((a - when).TotalMinutes) < 1);
        return await Page(updated);
    }
}
