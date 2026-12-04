using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All billing behaviour of the PublicApi. Maxio is the system of record; nothing is cached locally except the
/// duplicate-prevention claims.
/// </summary>
public class BillingService
{
    private const string BrandFamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users, ClaimStore claims,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> log)
    {
        _client = client;
        _users = users;
        _claims = claims;
        _brands = brands;
        _log = log;
    }

    // ---------------------------------------------------------------- boundary: budget + error translation

    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken callerToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time; the request may still be in progress.");
        }
        catch (BillingException)
        {
            throw;
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _log.LogError(rde, "Billing response unreadable (HTTP {Status}) for {Method} {Uri}", (int)rde.StatusCode, rde.Method, rde.RequestUri);
                return new BillingException(502, "The billing system returned a response that could not be processed.");
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                var reason = Reason(api);
                _log.LogWarning("Billing call {Method} {Uri} answered {Status}: {Reason}", api.Method, api.RequestUri, status, reason);
                if (status == 404) return new BillingException(404, $"Not found in the billing system. {reason}".Trim());
                if (status is 401 or 403) return new BillingException(502, "The billing system is unavailable.");
                if (status == 429) return new BillingException(503, "The billing system is busy; try again shortly.");
                if (status is >= 400 and < 500) return new BillingException(422, string.IsNullOrWhiteSpace(reason) ? "The billing system refused the request." : reason);
                return new BillingException(502, "The billing system failed to process the request.");
            }
            case SdkTimeoutException:
                return new BillingException(504, "The billing system did not answer in time.");
            case SdkConnectionException:
                return new BillingException(503, "The billing system is unreachable.");
            case AuthSchemeException:
                _log.LogError(ex, "Billing credentials rejected or missing");
                return new BillingException(502, "The billing system is unavailable.");
            default:
                return new BillingException(502, "The billing system failed to process the request.");
        }
    }

    private static string Join(IEnumerable<string> items) => string.Join("; ", items);

    private static string Reason(ApiException ex) => ex switch
    {
        ApiException<RawError> r => Truncate(r.Error.ReadAsString()),
        ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : RawText(e.Error),
        ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : RawText(e.Error),
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : RawText(e.Error),
        ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : RawText(e.Error),
        ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : RawText(e.Error),
        ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : RawText(e.Error),
        ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : RawText(e.Error),
        ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : RawText(e.Error),
        ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Truncate(System.Text.Json.JsonSerializer.Serialize(m)) : RawText(e.Error),
        ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Truncate(System.Text.Json.JsonSerializer.Serialize(m)) : RawText(e.Error),
        ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var c) ? Truncate(System.Text.Json.JsonSerializer.Serialize(c)) : RawText(e.Error),
        ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c) ? Truncate(System.Text.Json.JsonSerializer.Serialize(c)) : RawText(e.Error),
        _ => string.Empty
    };

    private static string RawText(ApiError error) => error.TryGetRawError(out var raw) ? Truncate(raw.ReadAsString()) : string.Empty;

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];

    private static bool IsStatus(ApiException ex, HttpStatusCode code) => ex.StatusCode == code;

    // ---------------------------------------------------------------- identity -> Maxio customer

    private static string CustomerReference(string userName) => "eshop:" + userName.Trim().ToLowerInvariant();

    private async Task<int?> FindCustomerIdAsync(string userName, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new() { Reference = CustomerReference(userName) }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (IsStatus(ex, HttpStatusCode.NotFound))
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(userName, ct);
        if (existing is int id) return id;

        var reference = CustomerReference(userName);
        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? userName;
        var first = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        if (string.IsNullOrWhiteSpace(first)) first = "Shopper";

        var result = await _claims.RunOnceAsync("Customer", reference, async token =>
        {
            try
            {
                var created = await _client.Customers.CreateCustomer(new()
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = first, Email = email, Reference = reference }
                    }
                }, cancellationToken: token);
                return created.Customer.Id!.Value.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is ApiException<CreateCustomerError> or SdkConnectionException)
            {
                // The create lost a race (reference taken) or its outcome is unknown: the customer may exist now.
                var found = await FindCustomerIdAsync(userName, token);
                if (found is int f) return f.ToString(CultureInfo.InvariantCulture);
                throw;
            }
        }, ct);
        return int.Parse(result, CultureInfo.InvariantCulture);
    }

    private async Task<Subscription> OwnedSubscriptionAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var notFound = new BillingException(404, "Subscription not found.");
        var customerId = await FindCustomerIdAsync(userName, ct) ?? throw notFound;
        var list = await _client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId }, cancellationToken: ct);
        if (!list.Any(s => s.Subscription?.Id == subscriptionId)) throw notFound;
        return await ReadSubscriptionAsync(subscriptionId, ct);
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
        => (await _client.Subscriptions.ReadSubscription(new() { SubscriptionId = id }, cancellationToken: ct)).Subscription
           ?? throw new BillingException(404, "Subscription not found.");

    // ---------------------------------------------------------------- 1. plans

    private async Task<(List<Product> Products, bool Truncated)> WalkProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Products.ListProducts(new() { Page = page, PerPage = PerPage }, cancellationToken: ct);
            all.AddRange(batch.Select(p => p.Product));
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private static bool IsOffered(Product p) => p.ArchivedAt is null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle);

    private async Task<Dictionary<int, string>> BrandNamesAsync(CancellationToken ct)
        => (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);

    private static PlanDto ToPlan(Product p, IReadOnlyDictionary<int, string> brands)
    {
        int? brandId = null;
        string? brand = null;
        var fh = p.ProductFamily?.Handle;
        if (fh is not null && fh.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(fh[BrandFamilyPrefix.Length..], out var bid))
        {
            brandId = bid;
            brand = brands.TryGetValue(bid, out var n) ? n : null;
        }
        return new PlanDto(p.Id ?? 0, p.Handle, p.Name, (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value, brand, brandId);
    }

    public Task<PlanListDto> ListPlansAsync(CancellationToken ct) => RunAsync(async token =>
    {
        var (products, truncated) = await WalkProductsAsync(token);
        var brands = await BrandNamesAsync(token);
        return new PlanListDto(products.Where(IsOffered).Select(p => ToPlan(p, brands)).ToList(), truncated);
    }, ct);

    private async Task<Product> OfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await WalkProductsAsync(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match is null)
        {
            if (truncated) throw new BillingException(503, "The plan list is incomplete; try again later.");
            throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
        }
        if (!IsOffered(match)) throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
        return match;
    }

    // ---------------------------------------------------------------- 2. subscribe

    private static bool IsLive(Subscription s) => s.State is { } st && st != SubscriptionState.Canceled && st != SubscriptionState.Expired;

    public Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct) => RunAsync(async token =>
    {
        var plan = await OfferedPlanAsync(planHandle, token);
        var handle = plan.Handle!;
        var site = (await _client.Sites.ReadSite(cancellationToken: token)).Site;
        // No card details: a collection method that never needs a payment profile.
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await EnsureCustomerAsync(userName, token);
        var current = (await _client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId }, cancellationToken: token))
            .Select(s => s.Subscription).Where(s => s is not null && s.Product?.Handle == handle).ToList();
        var live = current.FirstOrDefault(IsLive);
        if (live?.Id is int liveId)
            return await ViewAsync(await ReadSubscriptionAsync(liveId, token), token);

        var key = $"{CustomerReference(userName)}|{handle}|{current.Count}";
        var idText = await _claims.RunOnceAsync("Subscribe", key, async inner =>
        {
            try
            {
                var created = await _client.Subscriptions.CreateSubscription(new()
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = key
                        }
                    }
                }, cancellationToken: inner);
                return created.Subscription!.Id!.Value.ToString(CultureInfo.InvariantCulture);
            }
            catch (SdkConnectionException)
            {
                // Unknown outcome: the subscription may exist. Settle it by the reference we sent.
                try
                {
                    var found = await _client.Subscriptions.FindSubscription(new() { Reference = key }, cancellationToken: inner);
                    if (found.Subscription?.Id is int fid) return fid.ToString(CultureInfo.InvariantCulture);
                }
                catch (ApiException<FindSubscriptionError>) { }
                throw;
            }
        }, token);
        return await ViewAsync(await ReadSubscriptionAsync(int.Parse(idText, CultureInfo.InvariantCulture), token), token);
    }, ct);

    // ---------------------------------------------------------------- 3. subscription page

    private async Task<SubscriptionDto> ViewAsync(Subscription s, CancellationToken ct, string? note = null)
    {
        var paid = await IsPaidAsync(s, ct);
        var price = s.Product?.PriceInCents is long c ? c / 100m : (decimal?)null;
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Id, s.Product?.Handle, s.Product?.Name, price,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt, paid, note);
    }

    private async Task<bool> IsPaidAsync(Subscription s, CancellationToken ct)
    {
        if ((s.BalanceInCents ?? 0) > 0) return false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var res = await _client.Invoices.ListInvoices(new() { SubscriptionId = s.Id, Page = page, PerPage = PerPage }, cancellationToken: ct);
            foreach (var inv in res.Invoices)
            {
                if (inv.Status == InvoiceStatus.Draft || inv.Status == InvoiceStatus.Voided || inv.Status == InvoiceStatus.Canceled) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            }
            if (res.Invoices.Count < PerPage) return true;
        }
        throw new BillingException(503, "The invoice list is incomplete; cannot tell whether the subscription is paid.");
    }

    public Task<SubscriptionDto> GetSubscriptionAsync(string userName, int id, CancellationToken ct) => RunAsync(async token =>
        await ViewAsync(await OwnedSubscriptionAsync(userName, id, token), token), ct);

    // ---------------------------------------------------------------- 4/5. pause, resume, cancel, restart

    /// <summary>Re-reads the subscription a few times: a write whose answer was lost may still be landing.</summary>
    private async Task<Subscription> SettleAsync(int id, Func<Subscription, bool> reached, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        for (var i = 0; i < 4 && !reached(sub); i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            sub = await ReadSubscriptionAsync(id, ct);
        }
        return sub;
    }

    private static string StateName(Subscription s) => s.State?.Value ?? "unknown";

    private Task<SubscriptionDto> StateChangeAsync(string userName, int id, string verb, Func<Subscription, string?> refuse,
        Func<CancellationToken, Task> act, Func<Subscription, bool> reached, CancellationToken ct, string? note = null) => RunAsync(async token =>
    {
        var sub = await OwnedSubscriptionAsync(userName, id, token);
        var refusal = refuse(sub);
        if (refusal is not null) throw new BillingException(409, refusal);
        try
        {
            await act(token);
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            // Unknown outcome / already applied by a concurrent identical request: settle by reading the state back.
            var after = ex is SdkConnectionException ? await SettleAsync(id, reached, token) : await ReadSubscriptionAsync(id, token);
            if (!reached(after))
            {
                if (ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
                    throw new BillingException(409, $"Cannot {verb} this subscription: {Reason(api)}".Trim());
                throw;
            }
        }
        var final = await ReadSubscriptionAsync(id, token);
        if (!reached(final)) throw new BillingException(409, $"The subscription could not be {verb}d (state is {StateName(final)}).");
        return await ViewAsync(final, token, note);
    }, ct);

    public Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct) => StateChangeAsync(userName, id, "pause",
        s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing ? null
            : s.State == SubscriptionState.OnHold ? "The subscription is already paused." : $"A subscription in state '{StateName(s)}' cannot be paused.",
        t => _client.SubscriptionStatus.PauseSubscription(new() { SubscriptionId = id }, cancellationToken: t),
        s => s.State == SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct) => StateChangeAsync(userName, id, "resume",
        s => s.State == SubscriptionState.OnHold ? null : $"Only a paused subscription can be resumed (state is '{StateName(s)}').",
        t => _client.SubscriptionStatus.ResumeSubscription(new() { SubscriptionId = id }, cancellationToken: t),
        s => s.State != SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct) => StateChangeAsync(userName, id, "cancel",
        s => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired ? $"The subscription is already {StateName(s)}." : null,
        t => _client.SubscriptionStatus.CancelSubscription(new()
        {
            SubscriptionId = id,
            Body = new CancellationRequest { Subscription = new CancellationOptions { CancellationMessage = "Cancelled by shopper" } }
        }, cancellationToken: t),
        s => s.State == SubscriptionState.Canceled, ct);

    public Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct) => StateChangeAsync(userName, id, "restart",
        s => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded ? null
            : s.State == SubscriptionState.OnHold ? "The subscription is paused; resume it instead." : $"Only a cancelled subscription can be restarted (state is '{StateName(s)}').",
        t => _client.SubscriptionStatus.ReactivateSubscription(new()
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = true }
        }, cancellationToken: t),
        s => s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired, ct);

    // ---------------------------------------------------------------- 6. switch plan

    public Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle, CancellationToken ct) => RunAsync(async token =>
    {
        var plan = await OfferedPlanAsync(planHandle, token);
        var handle = plan.Handle!;
        var sub = await OwnedSubscriptionAsync(userName, id, token);
        if (sub.Product?.Handle == handle) throw new BillingException(409, "The subscription is already on that plan.");

        try
        {
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
                await MigrateAsync(id, handle, token);
            else
                await SwitchDeadAsync(sub, id, handle, token);
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            var after = ex is SdkConnectionException ? await SettleAsync(id, x => x.Product?.Handle == handle, token) : await ReadSubscriptionAsync(id, token);
            if (after.Product?.Handle != handle)
            {
                if (ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
                    throw new BillingException(409, $"Cannot switch this subscription: {Reason(api)}".Trim());
                throw;
            }
        }
        var final = await ReadSubscriptionAsync(id, token);
        if (final.Product?.Handle != handle) throw new BillingException(409, "The plan could not be switched.");
        return await ViewAsync(final, token);
    }, ct);

    private async Task MigrateAsync(int id, string handle, CancellationToken ct)
    {
        try
        {
            await _client.SubscriptionProducts.MigrateSubscriptionProduct(new()
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true } }
            }, cancellationToken: ct);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex) when ((int)ex.StatusCode == 422)
        {
            // Not eligible for a period-preserving migration: migrate without preserving the period.
            await _client.SubscriptionProducts.MigrateSubscriptionProduct(new()
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } }
            }, cancellationToken: ct);
        }
    }

    private async Task SwitchDeadAsync(Subscription sub, int id, string handle, CancellationToken ct)
    {
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.TrialEnded)
        {
            // A migration needs a live subscription: restart it (keeping what it owed), then migrate, so the shopper ends up on the new plan.
            await _client.SubscriptionStatus.ReactivateSubscription(new()
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = true }
            }, cancellationToken: ct);
            await MigrateAsync(id, handle, ct);
            return;
        }

        // Paused and other states: change the product in place, leaving the state alone.
        await _client.Subscriptions.UpdateSubscription(new()
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
        }, cancellationToken: ct);
    }

    // ---------------------------------------------------------------- 7. usage for a day

    public Task<UsageDayDto> UsageForDayAsync(string userName, int id, string? date, CancellationToken ct) => RunAsync(async token =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");

        var sub = await OwnedSubscriptionAsync(userName, id, token);
        var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero; // the site's offset
        var start = new DateTimeOffset(day.Date, offset);
        var end = start.AddDays(1);

        var comps = (await _client.SubscriptionComponents.ListSubscriptionComponents(new() { SubscriptionId = id }, cancellationToken: token))
            .Select(c => c.Component).Where(c => c is not null && c.Kind == ComponentKind.MeteredComponent).ToList();

        var rows = new List<UsageComponentDto>();
        var anyTruncated = false;
        foreach (var comp in comps)
        {
            var total = 0m;
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new()
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = start,
                    UntilDate = end,
                    Page = page,
                    PerPage = PerPage
                }, cancellationToken: token);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is not { } at || at.ToOffset(offset).Date != day.Date) continue;
                    total += QuantityOf(u);
                }
                if (usages.Count < PerPage) { truncated = false; break; }
            }
            anyTruncated |= truncated;
            rows.Add(new UsageComponentDto(comp!.ComponentId!.Value, comp.ComponentHandle, comp.Name, comp.UnitName, total, truncated));
        }
        var note = comps.Count == 0 ? "This subscription has no metered components." : null;
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows.Sum(r => r.Quantity), rows, anyTruncated, note);
    }, ct);

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- 8. staff: add plan

    private static string Slug(string s)
    {
        var slug = Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length > 40 ? slug[..40].Trim('-') : slug;
    }

    private async Task<CatalogBrand> ResolveBrandAsync(int? brandId, string? brandName, CancellationToken ct)
    {
        var all = await _brands.ListAsync(ct);
        CatalogBrand? brand = brandId is int bid
            ? all.FirstOrDefault(b => b.Id == bid)
            : !string.IsNullOrWhiteSpace(brandName) ? all.FirstOrDefault(b => string.Equals(b.Brand, brandName.Trim(), StringComparison.OrdinalIgnoreCase)) : null;
        if (brand is null)
            throw new BillingException(422, "brand must be one of the brands in the shop's catalog (give brandId or brand).");
        return brand;
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle, CancellationToken ct)
        => (await _client.ProductFamilies.ListProductFamilies(new(), cancellationToken: ct))
            .Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle);

    public Task<PlanDto> AddPlanAsync(AddPlanRequestBody body, CancellationToken ct) => RunAsync(async token =>
    {
        if (string.IsNullOrWhiteSpace(body.Name)) throw new BillingException(400, "name is required.");
        if (body.MonthlyPrice is not decimal price || price < 0 || decimal.Round(price, 2) != price)
            throw new BillingException(400, "monthlyPrice is required: a non-negative amount with at most two decimals.");
        var brand = await ResolveBrandAsync(body.BrandId, body.Brand, token);
        var familyHandle = BrandFamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);

        if (await FindFamilyAsync(familyHandle, token) is null)
        {
            await _claims.RunOnceAsync("Family", brand.Id.ToString(CultureInfo.InvariantCulture), async inner =>
            {
                try
                {
                    await _client.ProductFamilies.CreateProductFamily(new()
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle } }
                    }, cancellationToken: inner);
                }
                catch (Exception ex) when (ex is ApiException<CreateProductFamilyError> or SdkConnectionException)
                {
                    // Taken (a racing create won) or outcome unknown: it exists if the re-list finds it.
                    if (await FindFamilyAsync(familyHandle, inner) is null) throw;
                }
                return familyHandle;
            }, token);
        }

        var name = body.Name.Trim();
        var planHandle = $"eshop-{Slug(name)}-b{brand.Id}";
        var cents = (long)(price * 100m);
        var idText = await _claims.RunOnceAsync("Plan", planHandle, async inner =>
        {
            try
            {
                var created = await _client.Products.CreateProduct(new()
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = name,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                            Handle = planHandle
                        }
                    }
                }, cancellationToken: inner);
                return created.Product.Id!.Value.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is ApiException<CreateProductError> or SdkConnectionException)
            {
                try
                {
                    var found = await _client.Products.ReadProductByHandle(new() { ApiHandle = planHandle }, cancellationToken: inner);
                    if (found.Product.Id is int pid) return pid.ToString(CultureInfo.InvariantCulture);
                }
                catch (ApiException<RawError>) { }
                throw;
            }
        }, token);

        var product = (await _client.Products.ReadProduct(new() { ProductId = int.Parse(idText, CultureInfo.InvariantCulture) }, cancellationToken: token)).Product;
        return ToPlan(product, new Dictionary<int, string> { [brand.Id] = brand.Brand });
    }, ct);

    // ---------------------------------------------------------------- 9. staff: currency price

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequestBody body, CancellationToken ct) => RunAsync(async token =>
    {
        var currency = body.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency)) throw new BillingException(400, "currency is required.");
        if (body.Price is not decimal price || price < 0) throw new BillingException(400, "price is required and must not be negative.");

        var site = (await _client.Sites.ReadSite(cancellationToken: token)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the shop's primary currency; the plan price is already set in it.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"{currency} is not a currency enabled in the billing system.");

        Product product;
        try
        {
            product = (await _client.Products.ReadProduct(new() { ProductId = planId }, cancellationToken: token)).Product;
        }
        catch (ApiException<RawError> ex) when (IsStatus(ex, HttpStatusCode.NotFound))
        {
            throw new BillingException(404, "Plan not found.");
        }
        if (product.ArchivedAt is not null) throw new BillingException(409, "The plan is archived.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        async Task<ProductPricePoint> ReadPoint(CancellationToken t) =>
            (await _client.ProductPricePoints.ReadProductPricePoint(new() { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: t)).PricePoint;

        var point = await ReadPoint(token);
        if (point.Type == PricePointType.Custom) throw new BillingException(409, "The plan's price point is custom and cannot carry currency prices.");

        var key = $"{planId}|{currency}|{price.ToString(CultureInfo.InvariantCulture)}";
        await _claims.RunOnceAsync("CurrencyPrice", key, async inner =>
        {
            var current = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            try
            {
                if (current?.Id is int existingId)
                {
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new()
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price }] }
                    }, cancellationToken: inner);
                }
                else
                {
                    await _client.ProductPricePoints.CreateProductCurrencyPrices(new()
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = CurrencyUnits(price), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: inner);
                }
            }
            catch (SdkConnectionException)
            {
                // Unknown outcome: settle by reading the price point back.
                var re = await ReadPoint(inner);
                if (re.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) != true) throw;
            }
            return key;
        }, token);

        var stored = (await ReadPoint(token)).CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        if (stored is null) throw new BillingException(502, "The currency price was not stored by the billing system.");
        // The create call only carries whole units; a fractional price is applied with an update of the stored row.
        if (stored.Price is double sp && Math.Abs((decimal)sp - price) > 0.001m && stored.Id is int sid)
        {
            await _client.ProductPricePoints.UpdateProductCurrencyPrices(new()
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = sid, Price = (double)price }] }
            }, cancellationToken: token);
            stored = (await ReadPoint(token)).CurrencyPrices!.First(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }
        return new CurrencyPriceDto(planId, currency, (decimal)(stored.Price ?? 0), stored.FormattedPrice);
    }, ct);

    // The create contract takes an int; whole currency units are assumed (verified against the sandbox read-back above).
    private static int CurrencyUnits(decimal price) => (int)Math.Round(price, MidpointRounding.AwayFromZero);

    // ---------------------------------------------------------------- 10. staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) => RunAsync(async token =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");

        Subscription sub;
        try
        {
            sub = await ReadSubscriptionAsync(id, token);
        }
        catch (ApiException<RawError> ex) when (IsStatus(ex, HttpStatusCode.NotFound))
        {
            throw new BillingException(404, "Subscription not found.");
        }

        var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var when = new DateTimeOffset(day.Date.AddHours(12), offset); // midday on the day at the site's offset
        if (when <= DateTimeOffset.UtcNow) throw new BillingException(400, "date must be in the future.");

        string? note = null;
        if (sub.State == SubscriptionState.OnHold)
        {
            // Billing is stopped while on hold; lift the hold so the subscriber is billed on that date.
            await _client.SubscriptionStatus.ResumeSubscription(new() { SubscriptionId = id }, cancellationToken: token);
            note = "The subscription was paused; it has been resumed so that it is billed on the new date.";
        }
        else if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
        {
            throw new BillingException(409, $"A subscription in state '{StateName(sub)}' is not billed, so it has no next billing date to set.");
        }

        try
        {
            await _client.Subscriptions.UpdateSubscription(new()
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } }
            }, cancellationToken: token);
        }
        catch (Exception ex) when (ex is ApiException or SdkConnectionException)
        {
            var after = ex is SdkConnectionException ? await SettleAsync(id, x => BillsOn(x, day, offset), token) : await ReadSubscriptionAsync(id, token);
            if (!BillsOn(after, day, offset))
            {
                if (ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
                    throw new BillingException(422, $"Cannot set the next billing date: {Reason(api)}".Trim());
                throw;
            }
        }

        var final = await ReadSubscriptionAsync(id, token);
        if (!BillsOn(final, day, offset)) throw new BillingException(502, "The billing system did not apply the next billing date.");
        return await ViewAsync(final, token, note);
    }, ct);

    private static bool BillsOn(Subscription s, DateTime day, TimeSpan offset)
        => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt) is { } at && at.ToOffset(offset).Date == day.Date;
}
