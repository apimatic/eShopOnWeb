using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, int? Interval, string? IntervalUnit, string? Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string? State, decimal Balance, bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);
public record UsageEntryDto(long? Id, string? Memo, decimal Quantity, DateTimeOffset? CreatedAt);
public record UsageComponentDto(int ComponentId, string? Handle, string? Name, decimal Total, IReadOnlyList<UsageEntryDto> Entries);
public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

/// <summary>All Maxio calls of the subscription feature. Maxio is the system of record; nothing is persisted locally.</summary>
public class BillingService
{
    private const int MAX_PLAN_PAGES = 25;
    private const int MAX_USAGE_PAGES = 50;
    private const int MAX_INVOICE_PAGES = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _log = log;
    }

    // ---------------------------------------------------------------- errors

    private static BillingException Map(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        var reason = string.IsNullOrWhiteSpace(detail) ? $"the billing system answered HTTP {status}" : detail!;
        return status switch
        {
            404 => new BillingException(404, "not found at the billing system: " + reason, ex),
            401 or 403 => new BillingException(502, "billing system unavailable", ex),
            429 => new BillingException(503, "billing system is busy, try again later", ex),
            >= 400 and < 500 => new BillingException(422, "the billing system refused the request: " + reason, ex),
            _ => new BillingException(502, "billing system error", ex),
        };
    }

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<RawError> ex)
        {
            string? body = null;
            try { body = ex.Error.ReadAsString(); } catch (Exception) { }
            _log.LogWarning("Maxio {Method} {Status}: {Body}", ex.Method, (int)ex.StatusCode, body);
            throw Map(ex, body is { Length: > 0 and < 300 } && !body.TrimStart().StartsWith("<") ? body : null);
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio answer could not be read");
            throw new BillingException(502, "the billing system returned an answer that could not be processed", ex);
        }
        catch (ApiException ex)
        {
            _log.LogWarning("Maxio {Method} {Status}", ex.Method, (int)ex.StatusCode);
            throw Map(ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(502, "the billing system timed out", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "the billing system is unreachable", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or unusable");
            throw new BillingException(502, "billing system unavailable", ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new BillingException(502, "the billing system timed out");
        }
    }

    /// <summary>Same as Run, for operations whose typed error carries a message list.</summary>
    private Task<T> RunList<T, TErr>(Func<CancellationToken, Task<T>> call, Func<TErr, IReadOnlyList<string>?> errors,
        CancellationToken ct) where TErr : ApiError =>
        Run(async t =>
        {
            try { return await call(t); }
            catch (ApiException<TErr> ex)
            {
                var list = errors(ex.Error);
                _log.LogWarning("Maxio {Method} {Status}: {Errors}", ex.Method, (int)ex.StatusCode, list == null ? null : string.Join("; ", list));
                throw Map(ex, list is { Count: > 0 } ? string.Join("; ", list) : null);
            }
        }, ct);

    private static IReadOnlyList<string>? L(ErrorListResponse1? e) => e?.Errors;

    // ---------------------------------------------------------------- identity / ownership

    public static string CallerKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "the caller is not identified");
        return name.Trim().ToLowerInvariant();
    }

    private static bool SameKey(string? reference, string key) =>
        reference != null && string.Equals(reference.Trim().ToLowerInvariant(), key, StringComparison.Ordinal);

    private async Task<Customer?> FindCustomer(string key, CancellationToken ct)
    {
        try
        {
            var r = await Run(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = key }, cancellationToken: t), ct);
            return r.Customer;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription> GetOwned(string key, int subscriptionId, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            var r = await Run(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct);
            sub = r.Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "subscription not found");
        }
        if (sub == null || !SameKey(sub.Customer?.Reference, key))
            throw new BillingException(404, "subscription not found");
        return sub;
    }

    private async Task<Subscription> Reread(int id, CancellationToken ct)
    {
        var r = await Run(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);
        return r.Subscription ?? throw new BillingException(502, "the billing system returned no subscription");
    }

    /// <summary>Runs a state-changing call; if the connection fails the outcome is settled by re-reading the subscription.</summary>
    private async Task Write(Func<CancellationToken, Task> call, int subscriptionId, Func<Subscription, bool> done, CancellationToken ct)
    {
        try
        {
            await call(ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 502 && ex.InnerException is SdkConnectionException)
        {
            Subscription now;
            try { now = await Reread(subscriptionId, ct); }
            catch (BillingException) { throw new BillingException(502, "outcome unknown: check the subscription page", ex); }
            if (!done(now)) throw new BillingException(502, "the billing system could not be reached; the change was not applied", ex);
        }
    }

    // ---------------------------------------------------------------- plans

    private static bool IsOffered(Product p) => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle) && p.Id != null;

    private async Task<(List<Product> Products, bool Truncated)> LoadProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PLAN_PAGES; page++)
        {
            var p = page;
            var batch = await Run(t => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = 200 }, cancellationToken: t), ct);
            all.AddRange(batch.Select(b => b.Product).Where(x => x != null)!);
            if (batch.Count < 200) return (all.Where(IsOffered).ToList(), false);
        }
        return (all.Where(IsOffered).ToList(), true);
    }

    private async Task<HashSet<string>> BrandNames(CancellationToken ct) =>
        (await _brands.ListAsync(ct)).Select(b => b.Brand).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static PlanDto ToPlan(Product p, HashSet<string> brands)
    {
        var fam = p.ProductFamily?.Name;
        return new PlanDto(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, p.Description, (p.PriceInCents ?? 0) / 100m,
            p.Interval, p.IntervalUnit?.Value, fam != null && brands.Contains(fam) ? fam : null);
    }

    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        var (products, truncated) = await LoadProducts(ct);
        var brands = await BrandNames(ct);
        return new PlanListDto(products.Select(p => ToPlan(p, brands)).ToList(), truncated);
    }

    private async Task<Product> RequireOfferedHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required");
        var (products, truncated) = await LoadProducts(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match != null) return match;
        if (truncated) throw new BillingException(502, "the plan list could not be read completely; try again");
        throw new BillingException(422, $"unknown or archived plan '{handle}'");
    }

    // ---------------------------------------------------------------- subscriptions

    private static bool Terminal(SubscriptionState? s) =>
        s != null && (s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate);

    public async Task<SubscriptionDto> Subscribe(string? name, string? planHandle, CancellationToken ct)
    {
        var key = CallerKey(name);
        var plan = await RequireOfferedHandle(planHandle, ct);

        var customer = await FindCustomer(key, ct);
        if (customer == null)
        {
            var user = await _users.FindByNameAsync(name!);
            if (string.IsNullOrWhiteSpace(user?.Email))
                throw new BillingException(422, "your account has no e-mail address, which billing requires");
            var email = user!.Email!;
            var created = await RunList<CustomerResponse, CreateCustomerError>(
                t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = email.Split('@')[0], LastName = "Shopper", Email = email, Reference = key }
                    }
                }, cancellationToken: t),
                _ => new[] { "the customer could not be created" }, ct);
            customer = created.Customer;
        }
        if (customer?.Id == null) throw new BillingException(502, "the billing system returned no customer");
        var customerId = customer.Id.Value;

        var existing = await Run(t => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t), ct);
        if (existing.Any(s => s.Subscription != null && !Terminal(s.Subscription.State)
                              && string.Equals(s.Subscription.Product?.Handle, plan.Handle, StringComparison.Ordinal)))
            throw new BillingException(409, "already subscribed to this plan");

        var site = await Run(t => _client.Sites.ReadSite(cancellationToken: t), ct);
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var reference = Guid.NewGuid().ToString("N");
        SubscriptionResponse resp;
        try
        {
            resp = await RunList<SubscriptionResponse, CreateSubscriptionError>(
                t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? L(b) : null, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 502 && ex.InnerException is SdkConnectionException)
        {
            // unknown outcome: look the subscription up by the reference we sent
            try
            {
                resp = await Run(t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t), ct);
            }
            catch (BillingException) { throw new BillingException(502, "outcome unknown: check your subscriptions before retrying", ex); }
        }
        var sub = resp.Subscription ?? throw new BillingException(502, "the billing system returned no subscription");
        return await ToDto(sub, ct);
    }

    public async Task<SubscriptionDto> GetSubscription(string? name, int id, CancellationToken ct)
    {
        var sub = await GetOwned(CallerKey(name), id, ct);
        return await ToDto(sub, ct);
    }

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) != 0) return false;
        foreach (var status in new[] { InvoiceStatus.Open, InvoiceStatus.Pending })
        {
            var complete = false;
            for (var page = 1; page <= MAX_INVOICE_PAGES; page++)
            {
                var p = page;
                var r = await Run(t => _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = sub.Id, Status = status, Page = p, PerPage = 200 }, cancellationToken: t), ct);
                foreach (var inv in r.Invoices)
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                        return false;
                if (r.Invoices.Count < 200) { complete = true; break; }
            }
            if (!complete) throw new BillingException(502, "could not determine whether the subscription is paid; try again");
        }
        return true;
    }

    private async Task<SubscriptionDto> ToDto(Subscription sub, CancellationToken ct)
    {
        var paid = await IsPaid(sub, ct);
        return new SubscriptionDto(sub.Id ?? 0, sub.Product?.Handle, sub.Product?.Name, sub.State?.Value,
            (sub.BalanceInCents ?? 0) / 100m, paid, sub.CurrentPeriodEndsAt, sub.NextAssessmentAt, sub.CanceledAt);
    }

    public async Task<SubscriptionDto> Pause(string? name, int id, CancellationToken ct)
    {
        var sub = await GetOwned(CallerKey(name), id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"only an active subscription can be paused (state is {sub.State?.Value})");
        if (sub.NextAssessmentAt is { } next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new BillingException(409, "a subscription cannot be paused within 24 hours of its next billing date");
        await Write(t => RunList<SubscriptionResponse, PauseSubscriptionError>(
                x => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var b) ? L(b) : null, t),
            id, s => s.State == SubscriptionState.OnHold, ct);
        return await ToDto(await Reread(id, ct), ct);
    }

    public async Task<SubscriptionDto> Resume(string? name, int id, CancellationToken ct)
    {
        var sub = await GetOwned(CallerKey(name), id, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"only a paused subscription can be resumed (state is {sub.State?.Value})");
        await Write(t => RunList<SubscriptionResponse, ResumeSubscriptionError>(
                x => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var b) ? L(b) : null, t),
            id, s => s.State != SubscriptionState.OnHold, ct);
        return await ToDto(await Reread(id, ct), ct);
    }

    public async Task<SubscriptionDto> Cancel(string? name, int id, CancellationToken ct)
    {
        var sub = await GetOwned(CallerKey(name), id, ct);
        if (Terminal(sub.State))
            throw new BillingException(409, sub.State == SubscriptionState.Canceled ? "the subscription is already cancelled" : $"the subscription cannot be cancelled (state is {sub.State?.Value})");
        await Write(t => Run(x => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: x), t),
            id, s => s.State == SubscriptionState.Canceled, ct);
        return await ToDto(await Reread(id, ct), ct);
    }

    public async Task<SubscriptionDto> Restart(string? name, int id, CancellationToken ct)
    {
        var sub = await GetOwned(CallerKey(name), id, ct);
        if (sub.State != SubscriptionState.Canceled && sub.State != SubscriptionState.Unpaid && sub.State != SubscriptionState.TrialEnded)
            throw new BillingException(409, $"only a cancelled subscription can be restarted (state is {sub.State?.Value})");
        await Reactivate(id, ct);
        return await ToDto(await Reread(id, ct), ct);
    }

    private Task Reactivate(int id, CancellationToken ct) =>
        Write(t => RunList<SubscriptionResponse, ReactivateSubscriptionError>(
                x => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true }
                }, cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var b) ? L(b) : null, t),
            id, s => s.State != SubscriptionState.Canceled, ct);

    public async Task<SubscriptionDto> Switch(string? name, int id, string? planHandle, CancellationToken ct)
    {
        var key = CallerKey(name);
        var plan = await RequireOfferedHandle(planHandle, ct);
        var sub = await GetOwned(key, id, ct);
        var handle = plan.Handle!;
        if (string.Equals(sub.Product?.Handle, handle, StringComparison.Ordinal))
            throw new BillingException(409, "the subscription is already on this plan");

        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
        {
            try
            {
                await Migrate(id, handle, true, ct);
            }
            catch (BillingException ex) when (ex.StatusCode == 422)
            {
                // not eligible for a prorated migration: retry once without preserving the period
                await Migrate(id, handle, false, ct);
            }
        }
        else
        {
            await Write(t => RunList<SubscriptionResponse, UpdateSubscriptionError>(
                    x => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                    }, cancellationToken: x),
                    e => e.TryGetErrorListResponse1(out var b) ? L(b) : null, t),
                id, s => string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal), ct);
            // switching puts the shopper on the new plan: a cancelled subscription is brought back on it
            if (sub.State == SubscriptionState.Canceled) await Reactivate(id, ct);
        }
        var after = await Reread(id, ct);
        if (!string.Equals(after.Product?.Handle, handle, StringComparison.Ordinal))
            throw new BillingException(502, "the plan switch was not applied by the billing system");
        return await ToDto(after, ct);
    }

    private Task Migrate(int id, string handle, bool preservePeriod, CancellationToken ct) =>
        Write(t => RunList<SubscriptionResponse, MigrateSubscriptionProductError>(
                x => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod }
                    }
                }, cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var b) ? L(b) : null, t),
            id, s => string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal), ct);

    // ---------------------------------------------------------------- usage

    public async Task<UsageDayDto> UsageForDay(string? name, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD");
        await GetOwned(CallerKey(name), id, ct);

        var comps = await Run(t => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var metered = comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent).ToList();

        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var truncated = false;
        var result = new List<UsageComponentDto>();
        foreach (var comp in metered)
        {
            var componentId = comp!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            var complete = false;
            for (var page = 1; page <= MAX_USAGE_PAGES; page++)
            {
                var p = page;
                var batch = await Run(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = 200,
                }, cancellationToken: t), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt is not { } created) continue;
                    if (DateOnly.FromDateTime(created.DateTime) != day) continue; // site-local calendar day: the offset travels with the stamp
                    entries.Add(new UsageEntryDto(u.Id, u.Memo, QuantityOf(u.Quantity), created));
                }
                if (batch.Count < 200) { complete = true; break; }
            }
            if (!complete) truncated = true;
            result.Add(new UsageComponentDto(componentId, comp.ComponentHandle, comp.Name, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff

    private static string Slug(string s) =>
        Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public async Task<object> CreatePlan(string? planName, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planName)) throw new BillingException(400, "name is required");
        if (monthlyPrice is null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice is required: a non-negative amount with at most 2 decimals");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required");
        var priceInCents = (long)decimal.Round(monthlyPrice.Value * 100m);

        var brandRows = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        var canonical = brandRows.FirstOrDefault(b => string.Equals(b, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical == null)
            throw new BillingException(422, $"unknown brand '{brand}'; catalog brands: {string.Join(", ", brandRows)}");

        var families = await Run(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        var family = families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f?.ArchivedAt == null && string.Equals(f?.Name, canonical, StringComparison.OrdinalIgnoreCase));
        if (family?.Id == null)
        {
            var created = await RunList<ProductFamilyResponse, CreateProductFamilyError>(
                t => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = canonical } }
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? L(b) : null, ct);
            family = created.ProductFamily;
        }
        if (family?.Id == null) throw new BillingException(502, "the billing system returned no product family");
        var familyId = family.Id.Value;

        var handle = $"{Slug(canonical)}-{Slug(planName)}";
        var name = planName.Trim();
        object Shape(Product p) => new { planId = p.Id, handle = p.Handle, name = p.Name, price = (p.PriceInCents ?? 0) / 100m, brand = canonical, familyId };
        try
        {
            var resp = await RunList<ProductResponse, CreateProductError>(
                t => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = $"{name} ({canonical}) monthly plan",
                            PriceInCents = priceInCents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        }
                    }
                }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? L(b) : null, ct);
            return Shape(resp.Product);
        }
        catch (BillingException ex) when (ex.StatusCode == 502 && ex.InnerException is SdkConnectionException)
        {
            try
            {
                var found = await Run(t => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct);
                return Shape(found.Product);
            }
            catch (BillingException) { throw new BillingException(502, "outcome unknown: check the plan list before retrying", ex); }
        }
    }

    private async Task<ProductPricePoint> ReadPricePoint(int planId, int pricePointId, CancellationToken ct) =>
        (await Run(t => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: t), ct)).PricePoint;

    private static CurrencyPrice? Find(ProductPricePoint pp, string code) =>
        pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));

    private Task UpdateCurrency(int pricePointId, int currencyPriceId, decimal price, CancellationToken ct) =>
        RunList<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
            t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }] }
            }, cancellationToken: t),
            _ => new[] { "the currency price was rejected" }, ct);

    public async Task<object> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter ISO code");
        if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price)
            throw new BillingException(400, "price must be a positive amount with at most 2 decimals");
        var code = currency.Trim().ToUpperInvariant();
        var amount = price.Value;

        var (products, truncated) = await LoadProducts(ct);
        if (products.All(p => p.Id != planId))
            throw new BillingException(truncated ? 502 : 404, truncated ? "the plan list could not be read completely" : "plan not found");
        var product = (await Run(t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product;
        if (product.DefaultProductPricePointId is not { } pricePointId)
            throw new BillingException(409, "the plan has no default price point");
        if ((product.TrialPriceInCents ?? 0) != 0 || (product.InitialChargeInCents ?? 0) != 0)
            throw new BillingException(422, "the plan has trial or setup pricing; only plain monthly plans can get currency prices");

        var site = (await Run(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, "that is the site's primary currency; it has no separate currency price");
        var enabled = site.NonPrimaryCurrencies ?? new List<string>();
        if (!enabled.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"currency {code} is not enabled on the site; enabled: {string.Join(", ", enabled)}");

        var existing = Find(await ReadPricePoint(planId, pricePointId, ct), code);
        if (existing?.Id is { } existingId)
        {
            await UpdateCurrency(pricePointId, existingId, amount, ct);
        }
        else
        {
            await RunList<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                t => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)decimal.Truncate(amount), Role = CurrencyPriceRole.Baseline }]
                    }
                }, cancellationToken: t),
                _ => new[] { "the currency price was rejected" }, ct);
            if (decimal.Truncate(amount) != amount)
            {
                // the create call takes whole units only: set the exact amount with an update
                var made = Find(await ReadPricePoint(planId, pricePointId, ct), code);
                if (made?.Id is { } madeId) await UpdateCurrency(pricePointId, madeId, amount, ct);
            }
        }

        // read back and verify what Maxio actually holds
        var stored = Find(await ReadPricePoint(planId, pricePointId, ct), code);
        if (stored?.Price is not { } storedPrice || Math.Abs((decimal)storedPrice - amount) > 0.001m)
            throw new BillingException(502, $"the billing system holds {stored?.Price?.ToString(CultureInfo.InvariantCulture) ?? "no price"} for {code}, not the requested {amount.ToString(CultureInfo.InvariantCulture)}");
        return new { planId, currency = code, price = (decimal)storedPrice };
    }

    public async Task<object> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date)) throw new BillingException(400, "date is required");
        Subscription sub;
        try { sub = await Reread(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "subscription not found"); }
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"a subscription in state {sub.State?.Value} will not be billed");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "calendar-billed subscriptions cannot take a one-off next billing date");

        DateTimeOffset target;
        if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;
            target = new DateTimeOffset(d.ToDateTime(new TimeOnly(12, 0)), offset);
        }
        else if (!DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out target))
            throw new BillingException(400, "date must be YYYY-MM-DD");
        if (target <= DateTimeOffset.UtcNow)
            throw new BillingException(422, "the next billing date must be in the future");

        await Write(t => RunList<SubscriptionResponse, UpdateSubscriptionError>(
                x => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var b) ? L(b) : null, t),
            id, s => s.NextAssessmentAt?.ToOffset(target.Offset).Date == target.Date, ct);

        var after = await Reread(id, ct);
        var actual = after.NextAssessmentAt ?? after.CurrentPeriodEndsAt;
        if (actual == null || actual.Value.ToOffset(target.Offset).Date != target.Date)
            throw new BillingException(502, $"the billing system did not apply the date; next billing is {actual:yyyy-MM-dd}");
        return new { subscriptionId = id, nextBillingAt = actual };
    }
}
