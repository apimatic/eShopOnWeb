using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app can't carry out: carries the HTTP status and the reason for the caller.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Holds the body of the last refused Maxio call of the current async flow.</summary>
public class MaxioErrorCapture
{
    public static readonly AsyncLocal<MaxioErrorCapture?> Current = new();
    public string? Body { get; set; }
}

public class BillingService
{
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);
    // Serialises identical in-flight writes in this process (second caller waits and gets the first result).
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        var holder = new MaxioErrorCapture();
        MaxioErrorCapture.Current.Value = holder;
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException ex)
        {
            throw Translate(ex, holder);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were refused");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    private BillingException Translate(ApiException ex, MaxioErrorCapture holder)
    {
        var status = (int)ex.StatusCode;
        var reason = Reason(holder.Body);
        _logger.LogWarning("Maxio refused {Method} {Path} with HTTP {Status}: {Reason}", ex.Method, ex.RequestUri?.AbsolutePath, status, reason);
        if (ex is ResponseDeserializationException)
            return new BillingException(status is >= 400 and < 500 ? status : 502, "The billing system returned a response that could not be processed.", ex);
        return status switch
        {
            401 or 403 => new BillingException(502, "The billing system is unavailable.", ex),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", ex),
            404 => new BillingException(404, "Not found in the billing system.", ex),
            >= 400 and < 500 => new BillingException(status == 422 ? 422 : status, reason, ex),
            _ => new BillingException(502, "The billing system failed to process the request.", ex)
        };
    }

    private static string Reason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "The billing system refused the request.";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                    return string.Join("; ", errors.EnumerateArray().Select(e => e.ToString()));
                return Truncate(errors.ToString());
            }
        }
        catch (JsonException) { }
        return Truncate(body);
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];

    private static async Task<T> Exclusive<T>(string key, Func<Task<T>> work)
    {
        var gate = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try { return await work(); }
        finally { gate.Release(); }
    }

    private static BillingException NotFound(string what = "Subscription not found.") => new(404, what);

    // ---------------------------------------------------------------- plans

    private async Task<HashSet<string>> BrandNames(CancellationToken ct)
    {
        var all = await _brands.ListAsync(ct);
        return all.Select(b => b.Brand).Where(b => !string.IsNullOrWhiteSpace(b)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The plans a shopper may subscribe to: live products of a catalog brand's family that need no card.</summary>
    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var brands = await BrandNames(ct);
        var result = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var items = await Call(t => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: t), ct);
            if (items.Count == 0) break;
            foreach (var wrapper in items)
            {
                var p = wrapper.Product;
                if (p.ArchivedAt != null) continue;
                // A card can't be collected through this API, so plans that require one are not offered.
                if (p.RequireCreditCard == true) continue;
                var family = p.ProductFamily?.Name;
                if (family == null || !brands.Contains(family)) continue;
                result.Add(ToPlan(p));
            }
            if (items.Count < PerPage) break;
        }
        return (result, truncated);
    }

    private static PlanDto ToPlan(MaxioProduct p) => new()
    {
        PlanId = p.Id ?? 0,
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        Description = p.Description,
        Brand = p.ProductFamily?.Name,
        MonthlyPrice = p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.ToString()
    };

    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlans(ct);
        return new PlanListDto { Plans = plans, Truncated = truncated };
    }

    private async Task<PlanDto> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(422, "The plan could not be verified against the offered plans; try again later.");
        throw new BillingException(404, $"Plan '{handle}' is not available.");
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<MaxioSubscription> ReadOwned(int subscriptionId, string username, CancellationToken ct)
    {
        MaxioSubscription? sub;
        try
        {
            sub = (await Call(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct)).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw NotFound();
        }
        if (sub == null || !string.Equals(sub.Customer?.Reference, username, StringComparison.Ordinal))
            throw NotFound(); // somebody else's subscription looks exactly like a missing one
        return sub;
    }

    private async Task<MaxioSubscription> Reread(int id, CancellationToken ct) =>
        (await Call(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct)).Subscription
        ?? throw new BillingException(502, "The billing system returned no subscription.");

    private static SubscriptionDto ToDto(MaxioSubscription s, bool? paid = null) => new()
    {
        SubscriptionId = s.Id ?? 0,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        State = s.State?.ToString(),
        Paid = paid,
        NextBillingDate = s.CurrentPeriodEndsAt ?? s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
        PendingPlanHandle = s.NextProductHandle
    };

    private async Task<int> EnsureCustomer(string username, CancellationToken ct)
    {
        try
        {
            var c = await Call(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: t), ct);
            if (c.Customer?.Id is int id) return id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { }

        var user = await _users.FindByNameAsync(username);
        var email = user?.Email ?? (username.Contains('@') ? username : $"{username}@shop.invalid");
        try
        {
            var created = await Call(t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = username, LastName = "Shopper", Email = email, Reference = username }
                }
            }, cancellationToken: t), ct);
            return created.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer.");
        }
        catch (BillingException ex) when (ex.StatusCode is 422 or 502 or 504)
        {
            // A refusal (reference exists: another request got there first) or an unknown outcome: the work may be done.
            var c = await Call(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = username }, cancellationToken: t), ct);
            return c.Customer?.Id ?? throw ex;
        }
    }

    public async Task<SubscriptionDto> Subscribe(string username, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        return await Exclusive($"subscribe:{username}:{plan.Handle}".ToLowerInvariant(), async () =>
        {
            var customerId = await EnsureCustomer(username, ct);

            // A live subscription to this plan means the work is done (double click, retry, other instance).
            var existing = await Call(t => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t), ct);
            var live = existing.Select(e => e.Subscription).FirstOrDefault(s => s != null
                && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                && s.State != SubscriptionState.Canceled);
            if (live?.Id != null) return ToDto(live);

            var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = $"eshop:{username}:{plan.Handle}:{Guid.NewGuid():N}";
            try
            {
                var created = await Call(t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference
                        }
                    }
                }, cancellationToken: t), ct);
                return ToDto(created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
            }
            catch (BillingException ex) when (ex.StatusCode is 502 or 504)
            {
                // Unknown outcome: the write may have landed. Settle it by the reference we sent.
                try
                {
                    var found = await Call(t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t), ct);
                    if (found.Subscription != null) return ToDto(found.Subscription);
                }
                catch (BillingException) { }
                throw new BillingException(504, "The outcome of the subscription request is unknown; check your subscriptions before retrying.", ex);
            }
        });
    }

    public async Task<SubscriptionDto> GetSubscription(string username, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(id, username, ct);
        var paid = await IsPaid(sub, ct);
        return ToDto(sub, paid);
    }

    private async Task<bool> IsPaid(MaxioSubscription sub, CancellationToken ct)
    {
        // The shopper owes nothing only if the balance is known and clear, no open invoice has an amount due and the
        // subscription is not in a state where payment is outstanding.
        if (sub.BalanceInCents is not long balance || balance > 0) return false;
        var bad = new[] { SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure, SubscriptionState.Suspended };
        if (sub.State != null && bad.Any(b => sub.State == b)) return false;

        for (var page = 1; ; page++)
        {
            if (page > MaxPages) return false; // cannot prove nothing is owed
            var res = await Call(t => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PerPage
            }, cancellationToken: t), ct);
            foreach (var inv in res.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            }
            if (res.Invoices.Count < PerPage) break;
        }
        return true;
    }

    public async Task<SubscriptionDto> Pause(string username, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(id, username, ct);
        if (sub.State == SubscriptionState.OnHold) return ToDto(sub);
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription that is {sub.State} cannot be paused.");
        return await Transition(id, ct, t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => s.State == SubscriptionState.OnHold);
    }

    public async Task<SubscriptionDto> Resume(string username, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(id, username, ct);
        if (sub.State == SubscriptionState.Active) return ToDto(sub);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"Only a paused subscription can be resumed; this one is {sub.State}.");
        return await Transition(id, ct, t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => s.State != SubscriptionState.OnHold);
    }

    public async Task<SubscriptionDto> Cancel(string username, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(id, username, ct);
        if (sub.State == SubscriptionState.Canceled) return ToDto(sub);
        return await Transition(id, ct, t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
            s => s.State == SubscriptionState.Canceled);
    }

    public async Task<SubscriptionDto> Restart(string username, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(id, username, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {sub.State}.");
        return await Transition(id, ct, t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: t),
            s => s.State != SubscriptionState.Canceled);
    }

    /// <summary>Runs a state change; on an unknown outcome the subscription is re-read and the target state decides.</summary>
    private async Task<SubscriptionDto> Transition(int id, CancellationToken ct,
        Func<CancellationToken, Task<SubscriptionResponse>> call, Func<MaxioSubscription, bool> reached)
    {
        try
        {
            var res = await Call(call, ct);
            return ToDto(res.Subscription ?? await Reread(id, ct));
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 504)
        {
            try
            {
                var now = await Reread(id, ct);
                if (reached(now)) return ToDto(now);
            }
            catch (BillingException) { }
            throw new BillingException(504, "The outcome of the request is unknown; check the subscription before retrying.", ex);
        }
    }

    public async Task<SubscriptionDto> Switch(string username, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var sub = await ReadOwned(id, username, ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            return ToDto(sub); // already on that plan

        Func<CancellationToken, Task<SubscriptionResponse>> call;
        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
        {
            call = t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                }
            }, cancellationToken: t);
        }
        else
        {
            call = t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest
                {
                    Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                }
            }, cancellationToken: t);
        }

        var dto = await Transition(id, ct, call,
            s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));
        // Maxio may accept a change but only schedule it; the shopper must really be on the new plan.
        if (!string.Equals(dto.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase))
        {
            var again = await Reread(id, ct);
            if (!string.Equals(again.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, "The billing system did not move the subscription to the new plan.");
            return ToDto(again);
        }
        return dto;
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> Usage(string username, int id, DateTime day, CancellationToken ct)
    {
        var sub = await ReadOwned(id, username, ct);
        var comps = await Call(t => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var start = new DateTimeOffset(day.Date, TimeSpan.Zero);
        var result = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        foreach (var c in comps.Select(x => x.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null))
        {
            var componentId = c!.ComponentId!.Value;
            var entry = new UsageComponentDto { ComponentId = componentId, Name = c.Name, UnitName = c.UnitName };
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { entry.Truncated = true; break; }
                var usages = await Call(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    // Maxio filters on UTC dates while records carry the site's offset: ask for a wider window
                    // and keep only the records whose own calendar date is the picked day.
                    SinceDate = start.AddDays(-1),
                    UntilDate = start.AddDays(2),
                    Page = page,
                    PerPage = PerPage
                }, cancellationToken: t), ct);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u == null) continue;
                    // The usage must have been recorded on the picked day (in the time the record carries).
                    if (u.CreatedAt is DateTimeOffset at && at.Date != day.Date) continue;
                    decimal q = 0;
                    if (u.Quantity != null)
                    {
                        if (u.Quantity.TryGetInt(out var qi)) q = qi;
                        else if (u.Quantity.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) q = qd;
                    }
                    entry.Quantity += q;
                    entry.Records.Add(new UsageRecordDto { Quantity = q, Memo = u.Memo, RecordedAt = u.CreatedAt });
                }
                if (usages.Count < PerPage) break;
            }
            result.Truncated |= entry.Truncated;
            result.Components.Add(entry);
        }
        return result;
    }

    // ---------------------------------------------------------------- staff

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a non-negative amount with at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

        var brands = await BrandNames(ct);
        var catalogBrand = brands.FirstOrDefault(b => string.Equals(b, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand == null) throw new BillingException(400, $"'{brand}' is not a brand of the shop's catalog.");

        var handle = Slug($"{catalogBrand}-{name}");
        return await Exclusive($"plan:{handle}", async () =>
        {
            var familyId = await EnsureFamily(catalogBrand, ct);
            try
            {
                var existing = await Call(t => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct);
                if (existing.Product != null) return ToPlan(existing.Product); // already created
            }
            catch (BillingException ex) when (ex.StatusCode == 404) { }

            try
            {
                var created = await Call(t => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = $"{catalogBrand} plan: {name.Trim()}",
                            PriceInCents = (long)decimal.Round(monthlyPrice.Value * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                }, cancellationToken: t), ct);
                return ToPlan(created.Product ?? throw new BillingException(502, "The billing system returned no plan."));
            }
            catch (BillingException ex) when (ex.StatusCode is 422 or 502 or 504)
            {
                try
                {
                    var found = await Call(t => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct);
                    if (found.Product != null) return ToPlan(found.Product);
                }
                catch (BillingException) { }
                throw;
            }
        });
    }

    private async Task<int> EnsureFamily(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var fams = await Call(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        if (await Find() is int found) return found;
        try
        {
            var created = await Call(t => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } }
            }, cancellationToken: t), ct);
            if (created.ProductFamily?.Id is int id) return id;
        }
        catch (BillingException ex) when (ex.StatusCode is 422 or 502 or 504)
        {
            if (await Find() is int again) return again;
            throw;
        }
        throw new BillingException(502, "The billing system returned no product family.");
    }

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price is null || price < 0) throw new BillingException(400, "price must be a non-negative amount.");
        currency = currency.Trim().ToUpperInvariant();

        MaxioProduct? product;
        try
        {
            product = (await Call(t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Plan not found.");
        }
        if (product == null || product.ArchivedAt != null) throw new BillingException(404, "Plan not found.");
        var brands = await BrandNames(ct);
        if (product.ProductFamily?.Name is not string fam || !brands.Contains(fam))
            throw new BillingException(404, "Plan not found.");
        if (product.DefaultProductPricePointId is not int pricePointId)
            throw new BillingException(409, "The plan has no default price point.");

        var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the shop's main currency; the plan price already applies.");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(400, $"{currency} is not a currency the shop has enabled.");

        return await Exclusive($"currency:{planId}:{currency}", async () =>
        {
            async Task<IReadOnlyList<CurrencyPrice>> Current()
            {
                var pp = await Call(t => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true
                }, cancellationToken: t), ct);
                return pp.PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();
            }

            var existing = (await Current()).FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<CurrencyPrice> prices;
            if (existing?.Id is int existingId)
            {
                prices = (await Call(t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price.Value }] }
                }, cancellationToken: t), ct)).CurrencyPrices;
            }
            else
            {
                prices = (await Call(t => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Round(price.Value), Role = CurrencyPriceRole.Baseline }]
                    }
                }, cancellationToken: t), ct)).CurrencyPrices;
                var made = prices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (made?.Id is int madeId && (decimal?)made.Price != price)
                {
                    // The SDK's create takes whole units only; set the exact amount.
                    prices = (await Call(t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = madeId, Price = (double)price.Value }] }
                    }, cancellationToken: t), ct)).CurrencyPrices;
                }
            }

            var result = prices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                ?? (await Current()).FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(502, "The billing system did not confirm the currency price.");
            return new CurrencyPriceDto { PlanId = planId, Currency = result.Currency ?? currency, Price = (decimal?)result.Price ?? price.Value, FormattedPrice = result.FormattedPrice };
        });
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, DateTime date, CancellationToken ct)
    {
        MaxioSubscription sub;
        try { sub = await Reread(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw NotFound(); }

        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.Expired)
            throw new BillingException(409, $"A {sub.State} subscription has no next billing date to set.");
        // Billed on that date: midday UTC keeps the calendar date in every common site time zone.
        var at = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, TimeSpan.Zero);
        if (at <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");

        await Transition(id, ct, t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
        }, cancellationToken: t), s => OnDay(s, date));

        // The update response does not echo the date: confirm it by re-reading.
        var fresh = await Reread(id, ct);
        if (!OnDay(fresh, date))
            throw new BillingException(409, "The billing system did not move the next billing date to the requested day.");
        return ToDto(fresh);
    }

    private static bool OnDay(MaxioSubscription s, DateTime date)
    {
        var next = s.CurrentPeriodEndsAt ?? s.NextAssessmentAt;
        return next != null && (next.Value.UtcDateTime.Date == date.Date || next.Value.Date == date.Date);
    }
}
