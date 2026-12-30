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
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing on top of Maxio (system of record). One instance per request (scoped).
/// </summary>
public sealed class MaxioBilling
{
    public const string BrandFamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPlanPages = 25;
    private const int MaxSubscriptionPages = 10;
    private const int MaxInvoicePages = 10;
    private const int MaxUsagePages = 20;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    /// <summary>Shared by every write: the SDK never resends a write.</summary>
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly KeyedTurns _turns;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBilling> _logger;

    // Read token: request abort + budget. Write token: budget only (a hang-up never cuts a write).
    private CancellationToken _rt;
    private CancellationToken _wt;

    public MaxioBilling(MaxioAdvancedBillingClient client, KeyedTurns turns, UserManager<ApplicationUser> users,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _turns = turns;
        _users = users;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    private sealed class Budget : IDisposable
    {
        public CancellationTokenSource Linked = null!;
        public CancellationTokenSource Only = null!;
        public void Dispose() { Linked.Dispose(); Only.Dispose(); }
    }

    private Budget Begin(CancellationToken requestAborted)
    {
        var b = new Budget
        {
            Linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted),
            Only = new CancellationTokenSource(),
        };
        b.Linked.CancelAfter(CallBudget);
        b.Only.CancelAfter(CallBudget);
        _rt = b.Linked.Token;
        _wt = b.Only.Token;
        return b;
    }

    private static BillingException Map(int status, string? detail)
    {
        var text = string.IsNullOrWhiteSpace(detail) ? null : detail!.Trim();
        return status switch
        {
            404 => new BillingException(404, text ?? "Not found."),
            401 or 403 => new BillingException(502, "Billing system unavailable."),
            429 => new BillingException(503, "Billing system is busy; try again shortly."),
            >= 400 and < 500 => new BillingException(status == 400 ? 422 : status, text ?? "The billing system refused the request."),
            _ => new BillingException(502, "Billing system unavailable."),
        };
    }

    private static BillingException Translate(SdkException ex) => ex switch
    {
        ResponseDeserializationException r when (int)r.StatusCode is >= 200 and < 300
            => new BillingException(502, "The billing system returned a response that could not be processed; the outcome is unknown.", true, ex),
        ApiException a => Map((int)a.StatusCode, null),
        SdkTimeoutException => new BillingException(504, "The billing system did not answer in time; the outcome is unknown.", true, ex),
        SdkConnectionException => new BillingException(502, "The billing system could not be reached; the outcome is unknown.", true, ex),
        _ => new BillingException(502, "Billing system unavailable.", false, ex),
    };

    /// <summary>Case B operation (ApiException of RawError).</summary>
    private async Task<T> Raw<T>(Func<Task<T>> f)
    {
        try { return await f(); }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio {Method} {Uri} -> {Status}", ex.Method, ex.RequestUri, (int)ex.StatusCode);
            throw Map((int)ex.StatusCode, ex.Error.ReadAsString());
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw Translate(ex);
        }
    }

    /// <summary>Case A operation (typed error); describe extracts the provider's reason.</summary>
    private async Task<T> Typed<T, TErr>(Func<Task<T>> f, Func<TErr, string?> describe) where TErr : ApiError
    {
        try { return await f(); }
        catch (ApiException<TErr> ex)
        {
            _logger.LogWarning("Maxio {Method} {Uri} -> {Status}", ex.Method, ex.RequestUri, (int)ex.StatusCode);
            string? reason = null;
            try { reason = describe(ex.Error); } catch (Exception) { /* keep generic reason */ }
            if (reason == null && ex.Error.TryGetRawError(out var raw)) reason = raw.ReadAsString();
            throw Map((int)ex.StatusCode, reason);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw Translate(ex);
        }
    }

    private static string? ListReason(ErrorListResponseModel? m) => m == null ? null : string.Join("; ", m.Errors);

    /// <summary>A write goes out once; after a dropped connection one read decides whether it took effect.</summary>
    private static async Task<T> Reconciled<T>(Func<Task<T>> send, Func<Task<T?>> reconcile) where T : class
    {
        try { return await send(); }
        catch (BillingException e) when (e.Dropped)
        {
            var found = await reconcile();
            if (found != null) return found;
            throw new BillingException(502, "The billing system did not confirm the change; the outcome is unknown.", false, e);
        }
    }

    // ---------------------------------------------------------------- customers

    private async Task<int> EnsureCustomer(string username)
    {
        var existing = await FindCustomer(username);
        if (existing != null) return existing.Value;

        return await _turns.Take("customer:" + username, async () =>
        {
            var again = await FindCustomer(username);
            if (again != null) return again.Value;

            var user = await _users.FindByNameAsync(username);
            var email = user?.Email;
            if (string.IsNullOrWhiteSpace(email))
                email = username.Contains('@') ? username : username + "@shop.invalid";

            try
            {
                var created = await Reconciled(
                    () => Typed<CustomerResponse, CreateCustomerError>(
                        () => _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = username,
                                    LastName = "Shopper",
                                    Email = email!,
                                    Reference = username,
                                },
                            },
                        }, WriteOnce, _wt),
                        _ => null),
                    async () =>
                    {
                        var id = await FindCustomer(username);
                        return id == null ? null : new CustomerResponse { Customer = new Customer { Id = id } };
                    });
                return created.Customer?.Id ?? throw new BillingException(502, "Billing system returned no customer.");
            }
            catch (BillingException e) when (e.Status == 422)
            {
                // "already exists" style refusal on a repeat: read once more.
                var found = await FindCustomer(username);
                if (found != null) return found.Value;
                throw;
            }
        }, _rt);
    }

    private async Task<int?> FindCustomer(string username)
    {
        try
        {
            var r = await Raw(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = username }, null, _rt));
            return r.Customer?.Id;
        }
        catch (BillingException e) when (e.Status == 404)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- plans

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle, p.Name, p.Description,
        p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
        p.Interval, p.IntervalUnit?.ToString(),
        p.ProductFamily?.Handle != null && p.ProductFamily.Handle.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
            ? p.ProductFamily.Name : null,
        p.DefaultProductPricePointId);

    private async Task<(List<Product> Products, bool Truncated)> WalkPlans()
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var p = page;
            var batch = await Raw(() => _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = p, PerPage = PerPage }, null, _rt));
            all.AddRange(batch.Select(b => b.Product).Where(x => x != null && x.ArchivedAt == null)!);
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        using var _ = Begin(ct);
        var (products, truncated) = await WalkPlans();
        return new PlanListDto(products.Select(ToPlan).ToList(), truncated);
    }

    /// <summary>The plan must be one this app offers (in the plans list), never just a handle that exists.</summary>
    private async Task<Product> RequireOfferedPlan(string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await WalkPlans();
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal));
        if (match != null) return match;
        if (truncated) throw new BillingException(503, "Cannot verify the plan right now; try again shortly.");
        throw new BillingException(422, $"'{planHandle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<Subscription> ReadSub(int id)
    {
        var r = await Raw(() => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, null, _rt));
        return r.Subscription ?? throw new BillingException(502, "Billing system returned no subscription.");
    }

    private async Task<Subscription> Owned(string username, int id)
    {
        Subscription sub;
        try { sub = await ReadSub(id); }
        catch (BillingException e) when (e.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!string.Equals(sub.Customer?.Reference, username, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static bool Is(Subscription s, SubscriptionState st) => s.State == st;
    private static bool IsLive(Subscription s) =>
        !(Is(s, SubscriptionState.Canceled) || Is(s, SubscriptionState.Expired) || Is(s, SubscriptionState.FailedToCreate));

    private async Task<bool> IsPaid(Subscription sub)
    {
        if ((sub.BalanceInCents ?? 0) > 0) return false;
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var p = page;
            var r = await Raw(() => _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = p, PerPage = PerPage,
            }, null, _rt));
            foreach (var inv in r.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (r.Invoices.Count < PerPage) return true;
        }
        throw new BillingException(503, "Cannot determine whether the subscription is paid right now; try again shortly.");
    }

    private async Task<SubscriptionDto> View(Subscription sub)
    {
        var paid = await IsPaid(sub);
        var balance = (sub.BalanceInCents ?? 0) / 100m;
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.ToString(),
            new PlanRef(sub.Product?.Id, sub.Product?.Handle, sub.Product?.Name),
            sub.CurrentPeriodEndsAt, balance > 0 ? balance : 0m, paid, sub.CanceledAt);
    }

    public async Task<SubscriptionDto> GetSubscription(string username, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        return await View(await Owned(username, id));
    }

    public async Task<SubscriptionDto> Subscribe(string username, string? planHandle, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var plan = await RequireOfferedPlan(planHandle);
        var handle = plan.Handle!;
        var customerId = await EnsureCustomer(username);

        return await _turns.Take($"subscribe:{username}:{handle}", async () =>
        {
            async Task<Subscription?> FindLive()
            {
                for (var page = 1; page <= MaxSubscriptionPages; page++)
                {
                    var p = page;
                    var batch = await Raw(() => _client.Subscriptions.ListSubscriptions(
                        new MaxioAdvancedBilling.Requests.Subscriptions.ListSubscriptionsRequest { CustomerId = customerId, Page = p, PerPage = PerPage }, null, _rt));
                    var hit = batch.Select(b => b.Subscription)
                        .FirstOrDefault(s => s != null && IsLive(s) && s.Product?.Handle == handle);
                    if (hit != null) return hit;
                    if (batch.Count < PerPage) return null;
                }
                throw new BillingException(503, "Cannot verify existing subscriptions right now; try again shortly.");
            }

            var existing = await FindLive();
            if (existing != null) return await View(existing);

            // No card details: invoice-style collection, chosen from what the site supports.
            var site = (await Raw(() => _client.Sites.ReadSite(null, _rt))).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var created = await Reconciled(
                () => Typed<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                            },
                        },
                    }, WriteOnce, _wt),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : null),
                async () => { var f = await FindLive(); return f == null ? null : new SubscriptionResponse { Subscription = f }; });
            var sub = created.Subscription ?? throw new BillingException(502, "Billing system returned no subscription.");
            return await View(sub);
        }, _rt);
    }

    public async Task<SubscriptionDto> Pause(string username, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var sub = await Owned(username, id);
        if (Is(sub, SubscriptionState.OnHold)) return await View(sub);
        if (!IsLive(sub)) throw new BillingException(409, $"A subscription that is {sub.State} cannot be paused.");
        return await _turns.Take($"sub:{id}", async () =>
        {
            await Reconciled(
                () => Typed<SubscriptionResponse, PauseSubscriptionError>(
                    () => _client.SubscriptionStatus.PauseSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, WriteOnce, _wt),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : null),
                async () => { var s = await ReadSub(id); return Is(s, SubscriptionState.OnHold) ? new SubscriptionResponse { Subscription = s } : null; });
            return await View(await ReadSub(id));
        }, _rt);
    }

    public async Task<SubscriptionDto> Resume(string username, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var sub = await Owned(username, id);
        if (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)) return await View(sub);
        if (!Is(sub, SubscriptionState.OnHold)) throw new BillingException(409, $"A subscription that is {sub.State} cannot be resumed.");
        return await _turns.Take($"sub:{id}", async () =>
        {
            await Reconciled(
                () => Typed<SubscriptionResponse, ResumeSubscriptionError>(
                    () => _client.SubscriptionStatus.ResumeSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, WriteOnce, _wt),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : null),
                async () => { var s = await ReadSub(id); return (Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing)) ? new SubscriptionResponse { Subscription = s } : null; });
            return await View(await ReadSub(id));
        }, _rt);
    }

    public async Task<SubscriptionDto> Cancel(string username, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var sub = await Owned(username, id);
        if (Is(sub, SubscriptionState.Canceled)) return await View(sub);
        if (!IsLive(sub)) throw new BillingException(409, $"A subscription that is {sub.State} cannot be cancelled.");
        return await _turns.Take($"sub:{id}", async () =>
        {
            await Reconciled(
                () => Typed<SubscriptionResponse, CancelSubscriptionError>(
                    () => _client.SubscriptionStatus.CancelSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, WriteOnce, _wt),
                    _ => null),
                async () => { var s = await ReadSub(id); return Is(s, SubscriptionState.Canceled) ? new SubscriptionResponse { Subscription = s } : null; });
            return await View(await ReadSub(id));
        }, _rt);
    }

    public async Task<SubscriptionDto> Restart(string username, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var sub = await Owned(username, id);
        if (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)) return await View(sub);
        if (!Is(sub, SubscriptionState.Canceled)) throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is {sub.State}.");
        return await _turns.Take($"sub:{id}", async () =>
        {
            await Reconciled(
                () => Typed<SubscriptionResponse, ReactivateSubscriptionError>(
                    () => _client.SubscriptionStatus.ReactivateSubscription(
                        new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, WriteOnce, _wt),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : null),
                async () => { var s = await ReadSub(id); return (Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing)) ? new SubscriptionResponse { Subscription = s } : null; });
            return await View(await ReadSub(id));
        }, _rt);
    }

    public async Task<SubscriptionDto> Switch(string username, int id, string? planHandle, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var sub = await Owned(username, id);
        var plan = await RequireOfferedPlan(planHandle);
        var handle = plan.Handle!;
        if (sub.Product?.Handle == handle) return await View(sub);

        return await _turns.Take($"sub:{id}", async () =>
        {
            async Task<SubscriptionResponse?> OnPlan()
            {
                var s = await ReadSub(id);
                return s.Product?.Handle == handle ? new SubscriptionResponse { Subscription = s } : null;
            }

            if (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing))
            {
                await Reconciled(
                    () => Typed<SubscriptionResponse, MigrateSubscriptionProductError>(
                        () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                            new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = id,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = handle },
                                },
                            }, WriteOnce, _wt),
                        e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : null),
                    OnPlan);
            }
            else
            {
                await Reconciled(
                    () => Typed<SubscriptionResponse, UpdateSubscriptionError>(
                        () => _client.Subscriptions.UpdateSubscription(
                            new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                            {
                                SubscriptionId = id,
                                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
                            }, WriteOnce, _wt),
                        e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : null),
                    OnPlan);
            }

            var after = await ReadSub(id);
            if (after.Product?.Handle != handle)
                throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
            return await View(after);
        }, _rt);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> UsageForDay(string username, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");

        using var _ = Begin(ct);
        var sub = await Owned(username, id);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), offset);

        var comps = await Raw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, null, _rt));

        var result = new List<ComponentUsageDto>();
        foreach (var c in comps.Select(x => x.Component).Where(c => c != null && c.ComponentId.HasValue && c.Kind == ComponentKind.MeteredComponent))
        {
            decimal sum = 0;
            var complete = false;
            for (var page = 1; page <= MaxUsagePages && !complete; page++)
            {
                var p = page;
                var batch = await Raw(() => _client.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PerPage,
                    }, null, _rt));
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    if (u!.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.ToOffset(offset).DateTime) != day) continue;
                    sum += QuantityOf(u);
                }
                if (batch.Count < PerPage) complete = true;
            }
            if (!complete) throw new BillingException(503, "Usage for that day is too large to total right now; try again shortly.");
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, sum));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, result.Sum(r => r.Quantity));
    }

    private static decimal QuantityOf(Usage u)
    {
        var q = u.Quantity;
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brandName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice == null || monthlyPrice < 0) throw new BillingException(400, "monthlyPrice is required and cannot be negative.");
        if (string.IsNullOrWhiteSpace(brandName)) throw new BillingException(400, "brand is required.");
        var cents = decimal.Round(monthlyPrice.Value * 100m, 0, MidpointRounding.AwayFromZero);
        if (cents != monthlyPrice.Value * 100m) throw new BillingException(422, "monthlyPrice cannot have more than two decimal places.");

        using var _ = Begin(ct);
        var brands = await _brands.ListAsync(ct);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, brandName.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(422, $"'{brandName}' is not a brand in the shop's catalog.");

        var familyHandle = BrandFamilyPrefix + brand.Id;
        var familyId = await _turns.Take("family:" + familyHandle, () => EnsureFamily(familyHandle, brand.Brand), _rt);

        var slug = new string(name.Trim().ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        var planHandle = $"{(slug.Length == 0 ? "plan" : slug)}-{Guid.NewGuid().ToString("N")[..8]}";
        var created = await Reconciled(
            () => Typed<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = planHandle,
                            Description = $"{name.Trim()} ({brand.Brand})",
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, WriteOnce, _wt),
                e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : null),
            async () =>
            {
                var l = await Raw(() => _client.ProductFamilies.ListProductsForProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                    { ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture), PerPage = PerPage }, null, _rt));
                var hit = l.Select(x => x.Product).LastOrDefault(p => p != null && p.Handle == planHandle);
                return hit == null ? null : new ProductResponse { Product = hit };
            });
        return ToPlan(created.Product ?? throw new BillingException(502, "Billing system returned no product."));
    }

    private async Task<int> EnsureFamily(string handle, string? name)
    {
        async Task<int?> Find()
        {
            var fams = await Raw(() => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), null, _rt));
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == handle)?.Id;
        }
        var found = await Find();
        if (found != null) return found.Value;
        try
        {
            var r = await Reconciled(
                () => Typed<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name ?? handle, Handle = handle } },
                    }, WriteOnce, _wt),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : null),
                async () => { var id = await Find(); return id == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id } }; });
            return r.ProductFamily?.Id ?? throw new BillingException(502, "Billing system returned no product family.");
        }
        catch (BillingException e) when (e.Status == 422)
        {
            var again = await Find();
            if (again != null) return again.Value;
            throw;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price == null || price <= 0) throw new BillingException(400, "price is required and must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();

        using var _ = Begin(ct);
        Product product;
        try
        {
            product = (await Raw(() => _client.Products.ReadProduct(new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, null, _rt))).Product
                ?? throw new BillingException(404, "Plan not found.");
        }
        catch (BillingException e) when (e.Status == 404) { throw new BillingException(404, "Plan not found."); }
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(422, "The plan has no price point to price.");

        // Whether the currency is enabled on the site is Maxio's call: its refusal text is passed on.

        return await _turns.Take($"currency:{pricePointId}:{code}", async () =>
        {
            async Task<CurrencyPrice?> Current()
            {
                var pp = await Raw(() => _client.ProductPricePoints.ReadProductPricePoint(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                    { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, null, _rt));
                return pp.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            }
            bool Matches(CurrencyPrice? c) => c?.Price != null && (decimal)c.Price.Value == price.Value;

            var existing = await Current();
            if (Matches(existing)) return new CurrencyPriceDto(planId, code, price.Value);

            async Task<CurrencyPricesResponse?> Reconcile() =>
                Matches(await Current()) ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null;
            static string? Describe(ErrorArrayMapResponseModel? m) =>
                m?.Errors == null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

            if (existing?.Id == null)
            {
                if (price.Value != decimal.Truncate(price.Value))
                    throw new BillingException(422, "A new currency price must be a whole number.");
                await Reconciled(
                    () => Typed<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                            new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new CreateProductCurrencyPricesRequest
                                {
                                    CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline } },
                                },
                            }, WriteOnce, _wt),
                        e => e.TryGetErrorArrayMapResponseModel(out var m) ? Describe(m) : null),
                    Reconcile);
            }
            else
            {
                await Reconciled(
                    () => Typed<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                            new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new UpdateCurrencyPricesRequest
                                {
                                    CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value } },
                                },
                            }, WriteOnce, _wt),
                        e => e.TryGetErrorArrayMapResponseModel(out var m) ? Describe(m) : null),
                    Reconcile);
            }
            var after = await Current();
            if (!Matches(after)) throw new BillingException(502, "The billing system did not apply the currency price.");
            return new CurrencyPriceDto(planId, code, price.Value);
        }, _rt);
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<NextBillingDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");

        using var _ = Begin(ct);
        Subscription sub;
        try { sub = await ReadSub(id); }
        catch (BillingException e) when (e.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (!(Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)))
            throw new BillingException(409, $"The next billing date of a {sub.State} subscription cannot be set.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var when = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (when <= DateTimeOffset.UtcNow.AddHours(1))
            throw new BillingException(422, "The next billing date must be in the future.");

        bool OnDay(Subscription s) => s.CurrentPeriodEndsAt != null
            && DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.ToOffset(offset).DateTime) == day;
        if (OnDay(sub)) return new NextBillingDto(id, sub.CurrentPeriodEndsAt, sub.State?.ToString());

        return await _turns.Take($"sub:{id}", async () =>
        {
            await Reconciled(
                () => Typed<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
                        }, WriteOnce, _wt),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : null),
                async () => { var s = await ReadSub(id); return OnDay(s) ? new SubscriptionResponse { Subscription = s } : null; });
            var after = await ReadSub(id);
            if (!OnDay(after)) throw new BillingException(502, "The billing system did not apply the next billing date.");
            return new NextBillingDto(id, after.CurrentPeriodEndsAt, after.State?.ToString());
        }, _rt);
    }
}
