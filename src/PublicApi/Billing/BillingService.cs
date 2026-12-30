using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing with Maxio as the system of record. Every failure the app cannot
/// carry out surfaces as a <see cref="BillingException"/> (mapped to a 4xx/5xx with a reason).
/// </summary>
public class BillingService
{
    private const string BrandFamilyPrefix = "catalog-brand-";
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, Converge converge,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _converge = converge;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The whole-call budget. A read also stops when the caller hangs up; a write never does.</summary>
    private static CancellationTokenSource Budget(CancellationToken requestAborted, bool write)
    {
        if (write) return new CancellationTokenSource(CallBudget);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    /// <summary>Runs one SDK call and turns every SDK failure into a <see cref="BillingException"/>.</summary>
    private async Task<T> Run<T, TErr>(Func<Task<T>> call, Func<TErr, string?>? describe = null, int unprocessableAs = 422)
        where T : class where TErr : class
    {
        try { return await call(); }
        catch (ApiException<TErr> ex)
        {
            string? reason = null;
            try { reason = describe?.Invoke(ex.Error) ?? (ex.Error is RawError raw ? Trim(raw.ReadAsString()) : null); }
            catch (Exception) { /* the reason is best effort */ }
            throw Translate((int)ex.StatusCode, reason, unprocessableAs, ex);
        }
        catch (ApiException ex) // includes ResponseDeserializationException
        {
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
                throw new BillingException(502, "Maxio answered with a response that could not be read; the outcome is unknown.", true, ex);
            throw Translate(status, null, unprocessableAs, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "Maxio did not answer in time; the outcome is unknown.", true, ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "Maxio could not be reached; the outcome is unknown.", true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new BillingException(502, "The billing system is unavailable.", false, ex);
        }
    }

    private Task<T> Run<T>(Func<Task<T>> call, int unprocessableAs = 422) where T : class =>
        Run<T, RawError>(call, null, unprocessableAs);

    private static string? Trim(string? s) => s is null ? null : (s.Length > 300 ? s[..300] : s);

    private BillingException Translate(int status, string? reason, int unprocessableAs, Exception inner)
    {
        reason ??= $"Maxio refused the request (HTTP {status}).";
        _logger.LogWarning("Maxio answered {Status}: {Reason}", status, reason);
        return status switch
        {
            404 => new BillingException(404, reason, true, inner),
            401 or 403 => new BillingException(502, "The billing system is unavailable.", false, inner),
            429 => new BillingException(503, "The billing system is busy; try again shortly.", false, inner),
            422 => new BillingException(unprocessableAs, reason, true, inner),
            >= 400 and < 500 => new BillingException(status == 400 ? 400 : 409, reason, true, inner),
            _ => new BillingException(502, "The billing system failed to process the request.", true, inner),
        };
    }

    private static string Errors(ErrorListResponseModel m) => string.Join("; ", m.Errors);

    private static async Task<T?> Absent<T>(Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (BillingException ex) when (ex.Status == 404) { return null; }
    }

    private static bool IsLive(SubscriptionState? s) =>
        s is not null && !(s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate);

    private static bool IsRunning(SubscriptionState? s) =>
        s is not null && (s == SubscriptionState.Active || s == SubscriptionState.Trialing);

    private static decimal ParseMoney(string? s) =>
        decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    // ------------------------------------------------------------ brands / plans

    private async Task<Dictionary<int, string>> BrandNames(CancellationToken ct)
    {
        var all = await _brands.ListAsync(ct);
        return all.ToDictionary(b => b.Id, b => b.Brand);
    }

    private static int? BrandIdOf(string? familyHandle) =>
        familyHandle is not null && familyHandle.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
        && int.TryParse(familyHandle[BrandFamilyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id : null;

    private async Task<string?> SiteCurrency(CancellationToken ct) =>
        (await Run(() => _client.Sites.ReadSite(cancellationToken: ct))).Site?.Currency;

    private async Task<(List<PlanDto> Plans, bool Truncated)> LoadPlans(CancellationToken ct)
    {
        var brands = await BrandNames(ct);
        var currency = await SiteCurrency(ct);
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p0 = page;
            var batch = await Run(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = p0, PerPage = PerPage }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p.ArchivedAt is not null || p.Id is null || string.IsNullOrEmpty(p.Handle)) continue;
                if (BrandIdOf(p.ProductFamily?.Handle) is not { } brandId || !brands.TryGetValue(brandId, out var brandName)) continue;
                plans.Add(new PlanDto(p.Id.Value, p.Handle!, p.Name ?? p.Handle!, p.Description,
                    (p.PriceInCents ?? 0) / 100m, currency, brandId, brandName));
            }
            if (batch.Count < PerPage) return (plans, false);
        }
        return (plans, true);
    }

    public async Task<PlanListDto> ListPlans(CancellationToken requestAborted)
    {
        using var cts = Budget(requestAborted, false);
        var (plans, truncated) = await LoadPlans(cts.Token);
        return new PlanListDto(plans, truncated);
    }

    private async Task<PlanDto> RequirePlanByHandle(string handle, CancellationToken ct)
    {
        var (plans, truncated) = await LoadPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(503, "The plan list is too long to check right now.");
        throw new BillingException(404, $"There is no plan '{handle}' you can subscribe to.");
    }

    // -------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "A plan handle is required.");
        planHandle = planHandle.Trim();
        using var read = Budget(requestAborted, false);
        var plan = await RequirePlanByHandle(planHandle, read.Token);

        using var cts = Budget(requestAborted, true);
        var ct = cts.Token;
        var customer = await _converge.Once($"customer:{user}",
            () => FindCustomer(user, ct),
            () => CreateCustomerFor(user, ct), ct);

        var customerId = customer.Id ?? throw new BillingException(502, "Maxio returned a customer without an id.");
        var sub = await _converge.Once($"subscribe:{customerId}:{plan.Handle}",
            () => FindLiveSubscription(customerId, plan.Handle, ct),
            () => CreateSubscriptionFor(customerId, plan.Handle, ct), ct);
        return await ToDto(sub, ct);
    }

    private async Task<Customer?> FindCustomer(string user, CancellationToken ct)
    {
        var found = await Absent(() => Run(() => _client.Customers.ReadCustomerByReference(
            new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct)));
        return found?.Customer is { } c && string.Equals(c.Reference, user, StringComparison.Ordinal) ? c : null;
    }

    private async Task<Customer> CreateCustomerFor(string user, CancellationToken ct)
    {
        var at = user.IndexOf('@');
        var local = at > 0 ? user[..at] : user;
        var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "Shopper";
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Customer";
        var email = at > 0 ? user : $"{Slug(user)}@shoppers.invalid";
        var created = await Run<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = user }
                }
            }, cancellationToken: ct),
            e => e.TryGetCustomerErrorResponseModel(out var m) ? m.ToString() : null);
        return created.Customer ?? throw new BillingException(502, "Maxio returned no customer.");
    }

    private async Task<Subscription?> FindLiveSubscription(int customerId, string planHandle, CancellationToken ct)
    {
        for (var page = 1; page <= MaxPages; page++)
        {
            var p0 = page;
            var batch = await Run(() => _client.Subscriptions.ListSubscriptions(
                new ListSubscriptionsRequest { CustomerId = customerId, Page = p0, PerPage = PerPage }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var s = item.Subscription;
                if (s is not null && IsLive(s.State) && s.Product?.Handle == planHandle) return s;
            }
            if (batch.Count < PerPage) return null;
        }
        throw new BillingException(503, "Your subscriptions could not be checked right now; try again shortly.");
    }

    private async Task<Subscription> CreateSubscriptionFor(int customerId, string planHandle, CancellationToken ct)
    {
        var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var created = await Run<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
            new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method
                    }
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponseModel(out var m) ? Errors(m) : null);
        return created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    // ------------------------------------------------------------------ reads

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        var r = await Run(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    private async Task<Subscription> ReadOwned(string user, int id, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSubscription(id, ct); }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<decimal> AmountOwed(Subscription sub, CancellationToken ct)
    {
        var owed = sub.BalanceInCents is > 0 ? sub.BalanceInCents.Value / 100m : 0m;
        var subId = sub.Id ?? throw new BillingException(502, "Maxio returned a subscription without an id.");
        decimal due = 0m;
        foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Processing })
        {
            var complete = false;
            for (var page = 1; page <= 20 && !complete; page++)
            {
                var p0 = page;
                var resp = await Run(() => _client.Invoices.ListInvoices(
                    new ListInvoicesRequest { SubscriptionId = subId, Status = status, Page = p0, PerPage = PerPage },
                    cancellationToken: ct));
                foreach (var inv in resp.Invoices) due += ParseMoney(inv.DueAmount);
                complete = resp.Invoices.Count < PerPage;
            }
            if (!complete) throw new BillingException(503, "What you owe on this subscription could not be determined right now.");
        }
        return Math.Max(owed, due);
    }

    private async Task<SubscriptionDto> ToDto(Subscription sub, CancellationToken ct)
    {
        var owed = await AmountOwed(sub, ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.Value, sub.Product?.Handle, sub.Product?.Name,
            owed <= 0m, owed, sub.NextAssessmentAt, sub.CurrentPeriodEndsAt);
    }

    public async Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken requestAborted)
    {
        using var cts = Budget(requestAborted, false);
        return await ToDto(await ReadOwned(user, id, cts.Token), cts.Token);
    }

    // ------------------------------------------------------- state transitions

    private async Task<SubscriptionDto> Transition(string user, int id, string verb, Func<Subscription, bool> done,
        Func<CancellationToken, Task<SubscriptionResponse>> write, CancellationToken requestAborted)
    {
        using var read = Budget(requestAborted, false);
        await ReadOwned(user, id, read.Token);
        using var cts = Budget(requestAborted, true);
        var ct = cts.Token;
        var sub = await _converge.Once($"{verb}:{id}",
            async () => { var s = await ReadSubscription(id, ct); return done(s) ? s : null; },
            async () => (await write(ct)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription."), ct);
        return await ToDto(sub, ct);
    }

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) =>
        Transition(user, id, "pause", s => s.State == SubscriptionState.OnHold,
            c => Run<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                e => e.TryGetErrorListResponseModel(out var m) ? Errors(m) : null, 409), ct);

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) =>
        Transition(user, id, "resume", s => IsRunning(s.State), c => ResumeCall(id, c), ct);

    private Task<SubscriptionResponse> ResumeCall(int id, CancellationToken c) =>
        Run<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            e => e.TryGetErrorListResponseModel(out var m) ? Errors(m) : null, 409);

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) =>
        Transition(user, id, "cancel", s => s.State == SubscriptionState.Canceled,
            c => Run<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() }
                }, cancellationToken: c),
                e => e.TryGetCancelSubscriptionErrorResponse(out var m) ? m.ToString() : null, 409), ct);

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) =>
        Transition(user, id, "restart", s => IsRunning(s.State), c => ReactivateCall(id, c), ct);

    private Task<SubscriptionResponse> ReactivateCall(int id, CancellationToken c) =>
        Run<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest
                {
                    PreserveBalance = true,
                    Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true)
                }
            }, cancellationToken: c),
            e => e.TryGetErrorListResponseModel(out var m) ? Errors(m) : null, 409);

    public async Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "A plan handle is required.");
        planHandle = planHandle.Trim();
        using var read = Budget(requestAborted, false);
        await ReadOwned(user, id, read.Token);
        var plan = await RequirePlanByHandle(planHandle, read.Token);

        using var cts = Budget(requestAborted, true);
        var ct = cts.Token;
        bool OnTarget(Subscription s) => IsRunning(s.State) && s.Product?.Handle == plan.Handle;

        var sub = await _converge.Once($"switch:{id}:{plan.Handle}",
            async () => { var s = await ReadSubscription(id, ct); return OnTarget(s) ? s : null; },
            async () =>
            {
                for (var step = 0; step < 3; step++)
                {
                    var s = await ReadSubscription(id, ct);
                    if (OnTarget(s)) return s;
                    if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded)
                        await ReactivateCall(id, ct);
                    else if (s.State == SubscriptionState.OnHold)
                        await ResumeCall(id, ct);
                    else if (IsRunning(s.State))
                        await Run<SubscriptionResponse, MigrateSubscriptionProductError>(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = id,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                                }
                            }, cancellationToken: ct),
                            e => e.TryGetErrorListResponseModel(out var m) ? Errors(m) : null, 409);
                    else
                        throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be switched.");
                }
                var final = await ReadSubscription(id, ct);
                if (!OnTarget(final))
                    throw new BillingException(409, "The subscription could not be moved onto the new plan.");
                return final;
            }, ct);
        return await ToDto(sub, ct);
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDayDto> UsageForDay(string user, int id, DateOnly day, CancellationToken requestAborted)
    {
        using var cts = Budget(requestAborted, false);
        var ct = cts.Token;
        await ReadOwned(user, id, ct);
        var components = await Run(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        // The window is widened by a day each side (Maxio reads the dates in the site time zone); the exact day is picked client-side.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<ComponentUsageDto>();
        var truncated = false;
        foreach (var c in components)
        {
            var comp = c.Component;
            if (comp?.ComponentId is not { } componentId || comp.ArchivedAt is not null || !(comp.Kind == ComponentKind.MeteredComponent)) continue;
            var entries = new List<UsageEntryDto>();
            decimal total = 0m;
            var complete = false;
            for (var page = 1; page <= MaxPages && !complete; page++)
            {
                var p0 = page;
                var batch = await Run(() => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p0,
                        PerPage = PerPage
                    }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    var qty = QuantityText(u.Quantity);
                    total += ParseMoney(qty);
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, qty, u.Memo));
                }
                complete = batch.Count < PerPage;
            }
            if (!complete) truncated = true;
            result.Add(new ComponentUsageDto(componentId, comp.Name, total, entries));
        }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static string? QuantityText(MaxioAdvancedBilling.Models.AnyOf.QuantityAllocationPreviewItem? q)
    {
        if (q is null) return null;
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    // ------------------------------------------------------------------ staff

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice is null or <= 0m || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw new BillingException(422, "The monthly price must be positive with at most two decimals.");
        if (brandId is null) throw new BillingException(400, "A brand is required.");
        name = name.Trim();

        using var cts = Budget(requestAborted, true);
        var ct = cts.Token;
        var brand = await _brands.GetByIdAsync(brandId.Value, ct)
            ?? throw new BillingException(422, $"Brand {brandId} is not in the catalog.");
        var cents = (long)decimal.Round(monthlyPrice.Value * 100m);
        var familyHandle = BrandFamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);

        await _converge.Once($"family:{familyHandle}",
            async () => (await Run(() => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: ct)))
                .Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle && f.ArchivedAt is null),
            async () => (await Run<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponseModel(out var m) ? Errors(m) : null)).ProductFamily
                ?? throw new BillingException(502, "Maxio returned no product family."), ct);

        var handle = $"{brand.Id}-{Slug(name)}";
        if (handle.Length > 100) handle = handle[..100];
        var product = await _converge.Once($"product:{handle}",
            async () =>
            {
                var existing = (await Absent(() => Run(() => _client.Products.ReadProductByHandle(
                    new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))))?.Product;
                if (existing is null) return null;
                if (existing.ProductFamily?.Handle != familyHandle || existing.PriceInCents != cents || existing.ArchivedAt is not null)
                    throw new BillingException(409, $"A plan named '{name}' already exists for this brand with a different price.");
                return existing;
            },
            async () => (await Run<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(
                new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = $"{name} (monthly)",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponseModel(out var m) ? Errors(m) : null)).Product
                ?? throw new BillingException(502, "Maxio returned no product."), ct);

        return new PlanDto(product.Id ?? 0, product.Handle ?? handle, product.Name ?? name, product.Description,
            (product.PriceInCents ?? cents) / 100m, await SiteCurrency(ct), brand.Id, brand.Brand);
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
        if (price is null or <= 0m) throw new BillingException(422, "The price must be positive.");
        currency = currency.Trim().ToUpperInvariant();

        using var cts = Budget(requestAborted, true);
        var ct = cts.Token;
        var (plans, truncated) = await LoadPlans(ct);
        var plan = plans.FirstOrDefault(p => p.PlanId == planId);
        if (plan is null)
            throw truncated ? new BillingException(503, "The plan list is too long to check right now.")
                            : new BillingException(404, $"There is no plan {planId}.");

        var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the shop's main currency; a plan's own price is already in it.");
        if (site?.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not a currency this shop is set up to bill in.");

        var product = (await Run(() => _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point to attach a currency price to.");

        async Task<CurrencyPrice?> Existing()
        {
            for (var page = 1; page <= 20; page++)
            {
                var p0 = page;
                var resp = await Run(() => _client.ProductPricePoints.ListProductPricePoints(
                    new ListProductPricePointsRequest { ProductId = planId, CurrencyPrices = true, Page = p0, PerPage = 100 },
                    cancellationToken: ct));
                var pp = resp.PricePoints.FirstOrDefault(p => p.Id == pricePointId);
                var cp = pp?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (cp is not null) return cp;
                if (pp is not null || resp.PricePoints.Count < 100) return null;
            }
            throw new BillingException(503, "The plan's prices could not be checked right now.");
        }

        var wire = CurrencyPriceWire.ToWire(price.Value);
        await _converge.Once($"currency:{pricePointId}:{currency}",
            async () => { var c = await Existing(); return c is not null && CurrencyPriceWire.Matches(c.Price, price.Value) ? c : null; },
            async () =>
            {
                var current = await Existing();
                if (current is null)
                {
                    var created = await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice { Currency = currency, Price = (int)wire, Role = CurrencyPriceRole.Baseline }
                                }
                            }
                        }, cancellationToken: ct),
                        e => e.TryGetErrorArrayMapResponseModel(out var m) ? m.ToString() : null);
                    current = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                        ?? throw new BillingException(502, "Maxio did not confirm the currency price.");
                    // The create call only takes whole units; a fractional price is set exactly by the update that follows.
                    if (wire == price.Value) return current;
                }
                var updated = await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = current.Id ?? 0, Price = (double)price.Value } }
                        }
                    }, cancellationToken: ct),
                    e => e.TryGetErrorArrayMapResponseModel(out var m) ? m.ToString() : null);
                return updated.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                    ?? throw new BillingException(502, "Maxio did not confirm the currency price.");
            }, ct);
        return new CurrencyPriceDto(planId, currency, price.Value);
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date must be given as YYYY-MM-DD.");

        using var cts = Budget(requestAborted, true);
        var ct = cts.Token;
        var sub = await ReadSubscription(id, ct);
        if (!IsRunning(sub.State))
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed, so it has no billing date to set.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        if (day <= DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime))
            throw new BillingException(422, "The next billing date must be in the future.");
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        bool Done(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day;
        var updated = await _converge.Once($"nextbilling:{id}:{day:yyyy-MM-dd}",
            async () => { var s = await ReadSubscription(id, ct); return Done(s) ? s : null; },
            async () =>
            {
                await Run<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? Errors(m) : null);
                var s = await ReadSubscription(id, ct);
                if (!Done(s)) throw new BillingException(502, "Maxio did not move the next billing date as asked.");
                return s;
            }, ct);
        return await ToDto(updated, ct);
    }
}

internal static class CurrencyPriceWire
{
    // Maxio's create call takes an int; the unit is confirmed against the sandbox.
    public static decimal ToWire(decimal price) => decimal.Round(price, 0, MidpointRounding.AwayFromZero);
    public static bool Matches(double? stored, decimal requested) => stored is { } s && (decimal)s == requested;
}
