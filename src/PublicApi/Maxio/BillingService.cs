using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using SDK = MaxioAdvancedBilling;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>All Maxio-facing billing logic. Maxio is the system of record; nothing is stored locally.</summary>
public class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly SemaphoreSlim Gate = new(4);   // Maxio queues above 4 concurrent calls per site
    private const int MaxPages = 25;
    private const int PerPage = 200;

    private readonly MaxioClients _clients;
    private readonly BillingClaims _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioClients clients, BillingClaims claims, IReadRepository<CatalogBrand> brands, ILogger<BillingService> log)
    {
        _clients = clients;
        _claims = claims;
        _brands = brands;
        _log = log;
    }

    private MaxioAdvancedBillingClient R => _clients.Reads;
    private MaxioAdvancedBillingClient W => _clients.Writes;

    // ------------------------------------------------------------------ plumbing

    /// <summary>Runs one Maxio interaction under the total budget; translates SDK failures into BillingException.</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct, bool write = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        var unknown = write
            ? " The outcome is unknown - check the subscription before retrying."
            : "";
        try
        {
            return await work(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Maxio did not answer in time." + unknown);
        }
        catch (ApiException ex)
        {
            throw Translate(ex, write);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "Maxio did not answer in time." + unknown, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "Maxio could not be reached." + unknown, ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or rejected");
            throw new BillingException(502, "Billing provider is unavailable.", ex);
        }
    }

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try { return await call(ct); }
        finally { Gate.Release(); }
    }

    private BillingException Translate(ApiException ex, bool write)
    {
        var status = (int)ex.StatusCode;
        var detail = ex is ApiException<RawError> raw ? Trim(raw.Error.ReadAsString()) : DescribeTyped(ex);
        _log.LogWarning("Maxio answered HTTP {Status} for {Method}: {Detail}", status, ex.Method, detail);
        if (ex is ResponseDeserializationException)
            return status is >= 200 and < 300 && write
                ? new BillingException(502, "Maxio answered but the result could not be read. The outcome is unknown - check the subscription before retrying.", ex)
                : new BillingException(502, "Maxio returned a response that could not be processed.", ex);
        return status switch
        {
            404 => new BillingException(404, "Not found at the billing provider.", ex),
            422 or 400 => new BillingException(422, $"The billing provider refused the request: {detail}", ex),
            401 or 403 => new BillingException(502, "Billing provider is unavailable.", ex),
            429 => new BillingException(503, "Billing provider is busy; try again shortly.", ex),
            _ => new BillingException(502, "Billing provider failed to process the request.", ex),
        };
    }

    private static string DescribeTyped(ApiException ex)
    {
        // typed error bodies are operation specific; the raw text is reachable through the inherited accessor
        var err = ex.GetType().GetProperty("Error")?.GetValue(ex);
        if (err is ApiError apiError && apiError.TryGetRawError(out var raw))
            return Trim(raw.ReadAsString());
        return err?.ToString() is { } s ? Trim(s) : $"HTTP {(int)ex.StatusCode}";
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] : s;

    /// <summary>claim -> Maxio call -> release. A concurrent duplicate is refused before it reaches Maxio.</summary>
    private async Task<T> Claimed<T>(string key, Func<Task<T>> work)
    {
        if (!_claims.TryClaim(key))
            throw new BillingException(409, "The same request is already being processed.");
        try { return await work(); }
        finally { _claims.Release(key); }
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(c) ? c : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    private static bool IsNotFound(ApiException ex) => (int)ex.StatusCode == 404;

    // ------------------------------------------------------------------ plans

    /// <summary>The single definition of "a plan a shopper may subscribe to".</summary>
    private async Task<(List<PlanDto> Plans, bool Truncated)> GetOfferedAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        var families = await Call(t => R.ProductFamilies.ListProductFamilies(new SDK.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), ct);
        foreach (var fr in families.Take(50))
        {
            var fam = fr.ProductFamily;
            if (fam == null || fam.ArchivedAt != null || fam.Id == null) continue;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var pageNo = page;
                var products = await Call(t => R.ProductFamilies.ListProductsForProductFamily(
                    new SDK.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = fam.Id.Value.ToString(CultureInfo.InvariantCulture),
                        Page = pageNo,
                        PerPage = PerPage,
                    }, cancellationToken: t), ct);
                foreach (var pr in products)
                {
                    var p = pr.Product;
                    if (p == null || p.ArchivedAt != null || p.Id == null || string.IsNullOrEmpty(p.Handle)) continue;
                    plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, p.Description, p.PriceInCents ?? 0,
                        p.Interval, p.IntervalUnit?.ToString(), fam.Name));
                }
                if (products.Count < PerPage) break;
            }
        }
        if (families.Count > 50) truncated = true;
        return (plans, truncated);
    }

    public Task<PlanListResponse> ListPlansAsync(CancellationToken ct) => Run(async t =>
    {
        var (plans, truncated) = await GetOfferedAsync(t);
        return new PlanListResponse(plans, truncated);
    }, ct);

    private async Task<PlanDto> RequireOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, _) = await GetOfferedAsync(ct);
        return plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(404, $"No plan with handle '{handle}' is offered.");
    }

    // ------------------------------------------------------------------ customer / ownership

    private async Task<int?> FindCustomerIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            var c = await Call(t => R.Customers.ReadCustomerByReference(
                new SDK.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct);
            return c.Customer?.Id;
        }
        catch (ApiException ex) when (IsNotFound(ex)) { return null; }
    }

    private async Task<int> EnsureCustomerAsync(string reference, CancellationToken ct)
    {
        var existing = await FindCustomerIdAsync(reference, ct);
        if (existing != null) return existing.Value;

        if (!reference.Contains('@'))
            throw new BillingException(422, "Your account has no e-mail address, so a billing customer cannot be created.");
        var local = reference[..reference.IndexOf('@')];
        if (local.Length == 0) local = "Shopper";

        return await Claimed($"customer:{reference}", async () =>
        {
            try
            {
                var created = await Call(t => W.Customers.CreateCustomer(new SDK.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = local, Email = reference, Reference = reference },
                    },
                }, cancellationToken: t), ct);
                return created.Customer?.Id ?? throw new BillingException(502, "Billing provider returned no customer.");
            }
            catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException)
            {
                // outcome unknown: settle by re-reading with the reference we sent
                var found = await FindCustomerIdAsync(reference, ct);
                if (found != null) return found.Value;
                throw;
            }
        });
    }

    /// <summary>Loads the subscription only when it belongs to the caller; otherwise 404 (never reveals foreign ids).</summary>
    private async Task<Subscription> OwnedAsync(string user, int subscriptionId, CancellationToken ct)
    {
        var customerId = await FindCustomerIdAsync(user, ct) ?? throw new BillingException(404, "Subscription not found.");
        var mine = await Call(t => R.Customers.ListCustomerSubscriptions(
            new SDK.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t), ct);
        if (!mine.Any(s => s.Subscription?.Id == subscriptionId))
            throw new BillingException(404, "Subscription not found.");
        var sub = await Call(t => R.Subscriptions.ReadSubscription(
            new SDK.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct);
        var s = sub.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription.");
        if (!string.Equals(s.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private static string StateOf(Subscription s) => s.State?.ToString() ?? "unknown";

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var state = StateOf(s);
        var paid = false;
        var undetermined = false;
        if (s.BalanceInCents == null) undetermined = true;
        else if (s.BalanceInCents == 0 && state is not ("past_due" or "unpaid" or "soft_failure"))
        {
            paid = true;
            for (var page = 1; paid; page++)
            {
                if (page > 10) { paid = false; undetermined = true; break; }
                var pageNo = page;
                var inv = await Call(t => R.Invoices.ListInvoices(new SDK.Requests.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = s.Id,
                    Status = InvoiceStatus.Open,
                    Page = pageNo,
                    PerPage = PerPage,
                }, cancellationToken: t), ct);
                foreach (var i in inv.Invoices)
                {
                    if (i.SubscriptionId != null && i.SubscriptionId != s.Id) continue;
                    if (!decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) || due > 0)
                    { paid = false; break; }
                }
                if (inv.Invoices.Count < PerPage) break;
            }
        }
        return new SubscriptionDto(s.Id ?? 0, state, s.Product?.Handle, s.Product?.Name, paid, undetermined,
            s.BalanceInCents, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    // ------------------------------------------------------------------ shopper features

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct) => Run(async t =>
    {
        var plan = await RequireOfferedAsync(planHandle, t);
        return await Claimed($"subscribe:{user}:{plan.Handle}", async () =>
        {
            var customerId = await EnsureCustomerAsync(user, t);
            var current = await Call(x => R.Customers.ListCustomerSubscriptions(
                new SDK.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: x), t);
            if (current.Any(c => c.Subscription != null
                                 && string.Equals(c.Subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                                 && StateOf(c.Subscription) is not ("canceled" or "expired")))
                throw new BillingException(409, "You already have a subscription to this plan.");

            var site = await Call(x => R.Sites.ReadSite(cancellationToken: x), t);
            // No card details are accepted: invoice-style collection, the only mode that needs no payment method.
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = Guid.NewGuid().ToString("N");
            try
            {
                var created = await Call(x => W.Subscriptions.CreateSubscription(new SDK.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: x), t);
                return await ToDtoAsync(created.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription."), t);
            }
            catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException)
            {
                // outcome unknown: look the write up by the reference we sent
                try
                {
                    var found = await Call(x => R.Subscriptions.FindSubscription(
                        new SDK.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: x), t);
                    if (found.Subscription != null) return await ToDtoAsync(found.Subscription, t);
                }
                catch (ApiException) { }
                throw;
            }
        });
    }, ct, write: true);

    public Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct) => Run(async t =>
        await ToDtoAsync(await OwnedAsync(user, id, t), t), ct);

    private Task<SubscriptionDto> Lifecycle(string user, int id, string op, Func<Subscription, string?> precondition,
        Func<CancellationToken, Task<Subscription?>> act, Func<Subscription, bool> settled, CancellationToken ct) =>
        Run(async t =>
        {
            var s = await OwnedAsync(user, id, t);
            var refusal = precondition(s);
            if (refusal != null) throw new BillingException(409, refusal);
            return await Claimed($"{op}:{id}", async () =>
            {
                try
                {
                    var res = await act(t) ?? throw new BillingException(502, "Billing provider returned no subscription.");
                    return await ToDtoAsync(res, t);
                }
                catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException)
                {
                    // outcome unknown: re-read and settle from what Maxio holds
                    var now = (await R.Subscriptions.ReadSubscription(
                        new SDK.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
                    if (now != null && settled(now)) return await ToDtoAsync(now, t);
                    throw;
                }
            });
        }, ct, write: true);

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) => Lifecycle(user, id, "pause",
        s => StateOf(s) is "active" or "trialing" ? null : $"A subscription in state '{StateOf(s)}' cannot be paused.",
        async t => (await Call(x => W.SubscriptionStatus.PauseSubscription(
            new SDK.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: x), t)).Subscription,
        s => StateOf(s) == "on_hold", ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) => Lifecycle(user, id, "resume",
        s => StateOf(s) == "on_hold" ? null : $"Only a paused subscription can be resumed; this one is '{StateOf(s)}'.",
        async t => (await Call(x => W.SubscriptionStatus.ResumeSubscription(
            new SDK.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: x), t)).Subscription,
        s => StateOf(s) != "on_hold", ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) => Lifecycle(user, id, "cancel",
        s => StateOf(s) is "canceled" or "expired" ? $"The subscription is already '{StateOf(s)}'." : null,
        async t => (await Call(x => W.SubscriptionStatus.CancelSubscription(
            new SDK.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: x), t)).Subscription,
        s => StateOf(s) == "canceled", ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) => Lifecycle(user, id, "restart",
        s => StateOf(s) == "canceled" ? null : $"Only a cancelled subscription can be restarted; this one is '{StateOf(s)}'.",
        t => ReactivateAsync(id, t),
        s => StateOf(s) != "canceled", ct);

    private async Task<Subscription?> ReactivateAsync(int id, CancellationToken t) =>
        (await Call(x => W.SubscriptionStatus.ReactivateSubscription(new SDK.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
        }, cancellationToken: x), t)).Subscription;

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct) => Run(async t =>
    {
        var plan = await RequireOfferedAsync(planHandle, t);
        var s = await OwnedAsync(user, id, t);
        var state = StateOf(s);
        var sameProduct = string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
        if (sameProduct && state != "canceled")
            throw new BillingException(409, "The subscription is already on that plan.");
        if (state is not ("active" or "trialing" or "on_hold" or "canceled"))
            throw new BillingException(409, $"A subscription in state '{state}' cannot be switched.");

        return await Claimed($"switch:{id}", async () =>
        {
            try
            {
                if (state == "on_hold")
                    await Call(x => W.SubscriptionStatus.ResumeSubscription(
                        new SDK.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: x), t);

                if (state == "canceled")
                {
                    if (!sameProduct)
                        await Call(x => W.Subscriptions.UpdateSubscription(new SDK.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = plan.Handle, ProductChangeDelayed = false },
                            },
                        }, cancellationToken: x), t);
                    var re = await ReactivateAsync(id, t);
                    return await ToDtoAsync(re ?? throw new BillingException(502, "Billing provider returned no subscription."), t);
                }

                var migrated = await Call(x => W.SubscriptionProducts.MigrateSubscriptionProduct(
                    new SDK.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                        },
                    }, cancellationToken: x), t);
                return await ToDtoAsync(migrated.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription."), t);
            }
            catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException)
            {
                var now = (await R.Subscriptions.ReadSubscription(
                    new SDK.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
                if (now != null && string.Equals(now.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                    && StateOf(now) is "active" or "trialing")
                    return await ToDtoAsync(now, t);
                throw;
            }
        });
    }, ct, write: true);

    public Task<UsageResponse> UsageAsync(string user, int id, DateOnly date, CancellationToken ct) => Run(async t =>
    {
        await OwnedAsync(user, id, t);
        var comps = await Call(x => R.SubscriptionComponents.ListSubscriptionComponents(
            new SDK.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: x), t);
        var entries = new List<UsageEntryDto>();
        var truncated = false;
        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        foreach (var cr in comps)
        {
            var c = cr.Component;
            if (c?.ComponentId == null) continue;
            if (c.Kind == null || !(c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)) continue;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var pageNo = page;
                var usages = await Call(x => R.SubscriptionComponents.ListUsages(new SDK.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId.Value,
                    SinceDate = since,
                    UntilDate = since.AddDays(1),
                    Page = pageNo,
                    PerPage = PerPage,
                }, cancellationToken: x), t);
                foreach (var ur in usages)
                {
                    var u = ur.Usage;
                    if (u?.CreatedAt == null) continue;
                    // created_at carries the site's own offset, so its calendar date is the site day
                    if (DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != date) continue;
                    decimal q = 0;
                    if (u.Quantity != null)
                    {
                        if (u.Quantity.TryGetInt(out var qi)) q = qi;
                        else if (u.Quantity.TryGetString(out var qs)) decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out q);
                    }
                    entries.Add(new UsageEntryDto(u.Id, q, u.Memo, u.CreatedAt, c.ComponentId, c.Name));
                }
                if (usages.Count < PerPage) break;
            }
        }
        return new UsageResponse(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entries, truncated);
    }, ct);

    // ------------------------------------------------------------------ staff features

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest req, CancellationToken ct) => Run(async t =>
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "brand is required.");
        if (req.MonthlyPrice is null or <= 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a positive amount with at most 2 decimals.");

        var brands = await _brands.ListAsync(t);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(422, $"Brand '{req.Brand}' is not one of the catalog brands.");

        var familyHandle = Slug(brand.Brand);
        var planHandle = Slug(req.Name);
        if (planHandle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        return await Claimed($"plan:{planHandle}", async () =>
        {
            var families = await Call(x => R.ProductFamilies.ListProductFamilies(new SDK.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: x), t);
            var family = families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));
            if (family == null)
            {
                var made = await Call(x => W.ProductFamilies.CreateProductFamily(new SDK.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle },
                    },
                }, cancellationToken: x), t);
                family = made.ProductFamily;
            }
            var familyId = family?.Id ?? throw new BillingException(502, "Billing provider returned no product family.");

            try
            {
                var created = await Call(x => W.Products.CreateProduct(new SDK.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = req.Name.Trim(),
                            Description = req.Name.Trim(),
                            Handle = planHandle,
                            PriceInCents = (long)decimal.Round(req.MonthlyPrice.Value * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, cancellationToken: x), t);
                var p = created.Product ?? throw new BillingException(502, "Billing provider returned no product.");
                return new PlanDto(p.Id ?? 0, p.Handle ?? planHandle, p.Name ?? req.Name, p.Description, p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.ToString(), brand.Brand);
            }
            catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException)
            {
                var found = (await R.Products.ReadProductByHandle(
                    new SDK.Requests.Products.ReadProductByHandleRequest { ApiHandle = planHandle }, cancellationToken: t)).Product;
                if (found != null)
                    return new PlanDto(found.Id ?? 0, found.Handle ?? planHandle, found.Name ?? req.Name, found.Description, found.PriceInCents ?? 0, found.Interval, found.IntervalUnit?.ToString(), brand.Brand);
                throw;
            }
        });
    }, ct, write: true);

    public Task<IReadOnlyList<CurrencyPriceDto>> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest req, CancellationToken ct) => Run<IReadOnlyList<CurrencyPriceDto>>(async t =>
    {
        if (string.IsNullOrWhiteSpace(req.Currency)) throw new BillingException(400, "currency is required.");
        if (req.Price is null or <= 0 || req.Price != decimal.Truncate(req.Price.Value))
            throw new BillingException(400, "price must be a positive whole number of currency units.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        var site = (await Call(x => R.Sites.ReadSite(cancellationToken: x), t)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the primary currency of the shop; the plan is already priced in it.");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(422, $"{currency} is not a currency enabled for this shop.");

        var offered = (await GetOfferedAsync(t)).Plans;
        if (!offered.Any(p => p.Id == planId)) throw new BillingException(404, "Plan not found.");
        var product = (await Call(x => R.Products.ReadProduct(new SDK.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: x), t)).Product;
        var ppId = product?.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");

        var pp = await Call(x => R.ProductPricePoints.ReadProductPricePoint(new SDK.Requests.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = planId, PricePointId = ppId, CurrencyPrices = true,
        }, cancellationToken: x), t);
        var existing = pp.PricePoint?.CurrencyPrices;
        if (existing != null && existing.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(409, $"The plan already has a {currency} price.");

        return await Claimed($"currency:{ppId}:{currency}", async () =>
        {
            try
            {
                var res = await Call(x => W.ProductPricePoints.CreateProductCurrencyPrices(
                    new SDK.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)req.Price.Value, Role = CurrencyPriceRole.Baseline }],
                        },
                    }, cancellationToken: x), t);
                return (IReadOnlyList<CurrencyPriceDto>)res.CurrencyPrices.Select(c => new CurrencyPriceDto(c.Currency ?? "", c.Price, c.Role?.ToString())).ToList();
            }
            catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException)
            {
                var again = await R.ProductPricePoints.ReadProductPricePoint(new SDK.Requests.ProductPricePoints.ReadProductPricePointRequest
                { ProductId = planId, PricePointId = ppId, CurrencyPrices = true }, cancellationToken: t);
                var match = again.PricePoint?.CurrencyPrices?.Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
                if (match is { Count: > 0 })
                    return (IReadOnlyList<CurrencyPriceDto>)match.Select(c => new CurrencyPriceDto(c.Currency ?? "", c.Price, c.Role?.ToString())).ToList();
                throw;
            }
        });
    }, ct, write: true);

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? input, CancellationToken ct) => Run(async t =>
    {
        if (string.IsNullOrWhiteSpace(input)) throw new BillingException(400, "nextBillingDate is required.");
        DateTimeOffset when;
        if (DateOnly.TryParseExact(input.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            when = new DateTimeOffset(d.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        else if (!DateTimeOffset.TryParse(input.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out when))
            throw new BillingException(400, "nextBillingDate must be YYYY-MM-DD or an ISO-8601 timestamp.");
        if (when <= DateTimeOffset.UtcNow) throw new BillingException(400, "nextBillingDate must be in the future.");

        Subscription s;
        try
        {
            s = (await Call(x => R.Subscriptions.ReadSubscription(
                new SDK.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: x), t)).Subscription
                ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (ApiException ex) when (IsNotFound(ex)) { throw new BillingException(404, "Subscription not found."); }
        var state = StateOf(s);
        if (state is not ("active" or "trialing" or "past_due"))
            throw new BillingException(409, $"A subscription in state '{state}' is not billed; its next billing date cannot be set.");

        return await Claimed($"nextbilling:{id}", async () =>
        {
            Subscription? updated;
            try
            {
                updated = (await Call(x => W.Subscriptions.UpdateSubscription(new SDK.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
                }, cancellationToken: x), t)).Subscription;
            }
            catch (Exception ex) when (ex is SdkConnectionException or ResponseDeserializationException)
            {
                updated = (await R.Subscriptions.ReadSubscription(
                    new SDK.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
                if (updated?.CurrentPeriodEndsAt == null || updated.CurrentPeriodEndsAt.Value.Date != when.Date) throw;
            }
            return await ToDtoAsync(updated ?? throw new BillingException(502, "Billing provider returned no subscription."), t);
        });
    }, ct, write: true);
}
