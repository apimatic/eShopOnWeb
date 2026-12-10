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
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>All Maxio interaction. Maxio is the system of record: nothing about plans or subscriptions is stored locally.</summary>
public class BillingService
{
    private const string BrandFamilyPrefix = "eshop-brand-";
    private const int PerPage = 200;
    private const int MaxPlanPages = 50;
    private const int MaxFamilies = 100;
    private const int MaxUsagePages = 50;
    private const int MaxInvoicePages = 10;
    private const int MaxSubscriptionPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, Converge converge, ILogger<BillingService> logger)
    {
        _client = client;
        _converge = converge;
        _logger = logger;
    }

    // ---------------------------------------------------------------- boundary

    /// <summary>One boundary that turns every SDK failure into a BillingException (status + reason).</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted, bool write = false)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = ErrorText(ex);
            _logger.LogWarning("Maxio refused a call: HTTP {Status} {Detail}", status, detail);
            throw status switch
            {
                404 => new BillingException(404, "Not found in the billing system" + Suffix(detail), ex),
                401 or 403 => new BillingException(502, "Billing system unavailable", ex),
                429 => new BillingException(503, "Billing system is busy, try again later", ex),
                >= 400 and < 500 => new BillingException(status == 409 ? 409 : 422, detail ?? "The billing system rejected the request", ex),
                _ => new BillingException(502, "Billing system error", ex),
            };
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(503, "The billing system did not answer in time; the outcome is unknown, retry the request", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(503, "The billing system is unreachable; the outcome is unknown, retry the request", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing system credentials are not configured", ex);
        }
    }

    private static string Suffix(string? d) => string.IsNullOrWhiteSpace(d) ? "" : ": " + d;

    private static string? ErrorText(ApiException ex)
    {
        try
        {
            var err = ex.GetType().GetProperty("Error")?.GetValue(ex);
            if (err is RawError raw) return Trim(raw.ReadAsString());
            if (err is ApiError ae)
            {
                foreach (var m in ae.GetType().GetMethods().Where(m => m.Name.StartsWith("TryGet") && m.GetParameters().Length == 1))
                {
                    var args = new object?[] { null };
                    if (m.Invoke(ae, args) is true && args[0] != null)
                    {
                        if (args[0] is ErrorListResponse1 l) return Trim(string.Join("; ", l.Errors));
                        if (args[0] is RawError r) return Trim(r.ReadAsString());
                        if (args[0] is ErrorArrayMapResponse1 em) return Trim(System.Text.Json.JsonSerializer.Serialize(em.Errors));
                        return Trim(args[0]!.ToString());
                    }
                }
            }
        }
        catch { /* best effort */ }
        return null;
    }

    private static string? Trim(string? s) => s is null ? null : (s.Length > 300 ? s[..300] : s);

    // ---------------------------------------------------------------- plans

    private static int? BrandIdOf(string? familyHandle) =>
        familyHandle != null && familyHandle.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
        && int.TryParse(familyHandle[BrandFamilyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static PlanDto ToDto(Product p, int brandId, string? brandName) => new()
    {
        PlanId = p.Id ?? 0,
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        PriceInCents = p.PriceInCents ?? 0,
        BrandId = brandId,
        Brand = brandName,
    };

    /// <summary>The plans this shop offers: non-archived products in a brand family whose brand still exists.</summary>
    public Task<PlanListResponse> GetPlans(IReadOnlyDictionary<int, string> brands, CancellationToken ct) =>
        Run(c => LoadPlans(brands, c), ct);

    private async Task<PlanListResponse> LoadPlans(IReadOnlyDictionary<int, string> brands, CancellationToken ct)
    {
        var result = new PlanListResponse();
        var families = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        var matching = families
            .Select(f => f.ProductFamily)
            .Where(f => f != null && f.ArchivedAt == null && BrandIdOf(f.Handle) is { } b && brands.ContainsKey(b))
            .ToList();
        if (matching.Count > MaxFamilies) { result.Truncated = true; matching = matching.Take(MaxFamilies).ToList(); }

        foreach (var fam in matching)
        {
            var brandId = BrandIdOf(fam!.Handle)!.Value;
            for (var page = 1; ; page++)
            {
                if (page > MaxPlanPages) { result.Truncated = true; break; }
                var items = await _client.ProductFamilies.ListProductsForProductFamily(
                    new Req.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = "handle:" + fam.Handle,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct);
                foreach (var pr in items)
                {
                    var p = pr.Product;
                    if (p.ArchivedAt != null) continue;
                    result.Plans.Add(ToDto(p, brandId, brands[brandId]));
                }
                if (items.Count < PerPage) break;
            }
        }
        return result;
    }

    /// <summary>Invariant I1: a plan handle is accepted only if the plan list offers it.</summary>
    private async Task<PlanDto> ResolveOffered(string? handle, IReadOnlyDictionary<int, string> brands, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required");
        var list = await LoadPlans(brands, ct);
        var plan = list.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (list.Truncated) throw new BillingException(503, "Plan catalog too large to verify the plan handle");
        throw new BillingException(400, $"'{handle}' is not a plan that can be subscribed to");
    }

    // ---------------------------------------------------------------- customer + subscribe

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return string.Equals(r.Customer.Reference, reference, StringComparison.OrdinalIgnoreCase) ? r.Customer : null;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    private Task<Customer> EnsureCustomer(string reference, CancellationToken ct) =>
        _converge.Once("customer:" + reference.ToLowerInvariant(),
            c => FindCustomer(reference, c),
            async c =>
            {
                var local = reference.Contains('@') ? reference[..reference.IndexOf('@')] : reference;
                var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var first = parts.Length > 0 ? parts[0] : local;
                var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Shopper";
                var email = reference.Contains('@') ? reference : reference + "@example.com";
                var r = await _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = reference },
                    },
                }, cancellationToken: c);
                return r.Customer;
            }, ct);

    private static string SubscriptionReference(string customerRef, string planHandle) => $"{customerRef}|{planHandle}";

    private async Task<Subscription?> FindSubscriptionByReference(int customerId, string reference, CancellationToken ct)
    {
        for (var page = 1; page <= MaxSubscriptionPages; page++)
        {
            var items = await _client.Subscriptions.ListSubscriptions(new Req.Subscriptions.ListSubscriptionsRequest
            {
                CustomerId = customerId,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);
            var hit = items.Select(i => i.Subscription).FirstOrDefault(s => s != null && s.Reference == reference);
            if (hit != null) return hit;
            if (items.Count < PerPage) return null;
        }
        throw new BillingException(503, "Subscription list too large to check for an existing subscription");
    }

    public Task<SubscriptionDto> Subscribe(string user, string? planHandle, IReadOnlyDictionary<int, string> brands, CancellationToken ct) =>
        Run(async c =>
        {
            var plan = await ResolveOffered(planHandle, brands, c);
            var customer = await EnsureCustomer(user, c);
            var customerId = customer.Id ?? throw new BillingException(502, "Billing customer has no id");
            var reference = SubscriptionReference(user, plan.Handle);

            async Task<Subscription> CreateSub(CollectionMethod method, CancellationToken cc)
            {
                var r = await _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            Reference = reference,
                            PaymentCollectionMethod = method,
                        },
                    },
                }, cancellationToken: cc);
                return r.Subscription ?? throw new BillingException(502, "Billing system returned no subscription");
            }

            var sub = await _converge.Once("subscribe:" + reference.ToLowerInvariant(),
                x => FindSubscriptionByReference(customerId, reference, x),
                async x =>
                {
                    try { return await CreateSub(CollectionMethod.Remittance, x); }
                    catch (ApiException ex) when ((int)ex.StatusCode == 422
                        && (ErrorText(ex) ?? "").Contains("collection", StringComparison.OrdinalIgnoreCase))
                    {
                        return await CreateSub(CollectionMethod.Invoice, x);
                    }
                }, c);
            if (sub.State == SubscriptionState.Canceled)
                throw new BillingException(409, "You already had this plan and cancelled it; restart that subscription instead");
            return await ToDto(sub, withPaid: true, c);
        }, ct, write: true);

    // ---------------------------------------------------------------- read / ownership

    private async Task<Subscription> ReadOwned(string user, int id, CancellationToken ct)
    {
        var sub = await ReadAny(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found");
        return sub;
    }

    private async Task<Subscription> ReadAny(int id, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return r.Subscription ?? throw new BillingException(404, "Subscription not found");
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found", ex);
        }
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, bool withPaid, CancellationToken ct)
    {
        var dto = new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            BalanceInCents = s.BalanceInCents ?? 0,
            NextBillingAt = s.NextAssessmentAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        };
        if (withPaid)
        {
            var (paid, verified) = await ComputePaid(s, ct);
            dto.Paid = paid;
            dto.PaidVerified = verified;
        }
        return dto;
    }

    private async Task<(bool paid, bool verified)> ComputePaid(Subscription s, CancellationToken ct)
    {
        if ((s.BalanceInCents ?? 0) > 0) return (false, true);
        if (s.State == SubscriptionState.PastDue || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.SoftFailure)
            return (false, true);
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var r = await _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PerPage,
            }, cancellationToken: ct);
            foreach (var inv in r.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return (false, true);
            }
            if (r.Invoices.Count < PerPage) return (true, true);
        }
        return (false, false);
    }

    public Task<SubscriptionDto> Get(string user, int id, CancellationToken ct) =>
        Run(async c => await ToDto(await ReadOwned(user, id, c), true, c), ct);

    // ---------------------------------------------------------------- state changes

    private Task<SubscriptionDto> Transition(string user, int id, string intent, Func<Subscription, bool> isDone,
        Func<Subscription, CancellationToken, Task<Subscription>> write, CancellationToken ct) =>
        Run(async c =>
        {
            await ReadOwned(user, id, c); // ownership before anything else
            var sub = await _converge.Once($"sub:{id}:{intent}",
                async x => { var s = await ReadAny(id, x); return isDone(s) ? s : null; },
                async x => await write(await ReadAny(id, x), x), c);
            return await ToDto(sub, true, c);
        }, ct, write: true);

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) =>
        Transition(user, id, "pause", s => s.State == SubscriptionState.OnHold,
            async (_, c) => (await _client.SubscriptionStatus.PauseSubscription(
                new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)).Subscription!, ct);

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) =>
        Transition(user, id, "resume", IsLive,
            async (_, c) => (await _client.SubscriptionStatus.ResumeSubscription(
                new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)).Subscription!, ct);

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) =>
        Transition(user, id, "cancel", s => s.State == SubscriptionState.Canceled,
            async (_, c) => (await _client.SubscriptionStatus.CancelSubscription(
                new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)).Subscription!, ct);

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) =>
        Transition(user, id, "restart", IsLive,
            async (s, c) =>
            {
                if (s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Unpaid && s.State != SubscriptionState.TrialEnded)
                    throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be restarted");
                return (await _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                }, cancellationToken: c)).Subscription!;
            }, ct);

    public Task<SubscriptionDto> Switch(string user, int id, string? planHandle, IReadOnlyDictionary<int, string> brands, CancellationToken ct) =>
        Run(async c =>
        {
            var plan = await ResolveOffered(planHandle, brands, c);
            await ReadOwned(user, id, c);
            await _converge.Once($"sub:{id}:switch:{plan.Handle}",
                async x => { var s = await ReadAny(id, x); return s.Product?.Handle == plan.Handle ? s : null; },
                async x =>
                {
                    var cur = await ReadAny(id, x);
                    if (IsLive(cur))
                    {
                        return (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                            },
                        }, cancellationToken: x)).Subscription!;
                    }
                    // Not active/trialing (e.g. canceled): a plain product change; the subscription keeps its state.
                    return (await _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                    }, cancellationToken: x)).Subscription!;
                }, c);
            var after = await ReadAny(id, c);
            if (after.Product?.Handle != plan.Handle)
                throw new BillingException(502, "The billing system did not move the subscription to the new plan");
            return await ToDto(after, true, c);
        }, ct, write: true);

    // ---------------------------------------------------------------- usage

    private static TimeSpan SiteOffset(Subscription s)
    {
        var anchor = s.CurrentPeriodEndsAt ?? s.NextAssessmentAt ?? s.CanceledAt ?? s.CreatedAt;
        return anchor?.Offset ?? throw new BillingException(409, "Cannot determine the billing time zone for this subscription");
    }

    public Task<UsageResponse> Usage(string user, int id, DateOnly day, CancellationToken ct) =>
        Run(async c =>
        {
            var sub = await ReadOwned(user, id, c);
            var offset = SiteOffset(sub);
            var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
            var end = start.AddDays(1);
            var response = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

            var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c);
            foreach (var comp in comps.Select(x => x.Component).Where(x => x != null && x.Kind == ComponentKind.MeteredComponent && x.ArchivedAt == null))
            {
                var componentId = comp!.ComponentId ?? 0;
                decimal total = 0;
                for (var page = 1; ; page++)
                {
                    if (page > MaxUsagePages) { response.Truncated = true; break; }
                    var usages = await _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = start,
                        UntilDate = end,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: c);
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u?.CreatedAt is { } at && (at < start || at >= end)) continue;
                        total += QuantityOf(u);
                    }
                    if (usages.Count < PerPage) break;
                }
                response.Components.Add(new UsageComponentDto { ComponentId = componentId, ComponentHandle = comp.ComponentHandle, Quantity = total });
            }
            return response;
        }, ct);

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.Usage? u)
    {
        if (u?.Quantity == null) return 0;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        if (u.Quantity.TryGetInt(out var i)) return i;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    public Task<PlanDto> CreatePlan(string? name, decimal monthlyPrice, int brandId, string brandName, CancellationToken ct) =>
        Run(async c =>
        {
            if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required");
            if (monthlyPrice < 0) throw new BillingException(400, "monthlyPrice must not be negative");
            var cents = (long)Math.Round(monthlyPrice * 100m, MidpointRounding.AwayFromZero);
            var familyHandle = BrandFamilyPrefix + brandId.ToString(CultureInfo.InvariantCulture);
            var handle = $"plan-{brandId}-{Slug(name)}";

            await _converge.Once("family:" + familyHandle,
                async x =>
                {
                    var all = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: x);
                    return all.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == familyHandle);
                },
                async x => (await _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = familyHandle } },
                }, cancellationToken: x)).ProductFamily!, c);

            var product = await _converge.Once("plan:" + handle,
                async x =>
                {
                    try { return (await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x)).Product; }
                    catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
                },
                async x => (await _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                            Description = "Subscription plan",
                        },
                    },
                }, cancellationToken: x)).Product, c);

            if ((product.PriceInCents ?? 0) != cents)
                throw new BillingException(409, "A plan with this name already exists for the brand with another price");
            return ToDto(product, brandId, brandName);
        }, ct, write: true);

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal price, IReadOnlyDictionary<int, string> brands, CancellationToken ct) =>
        Run(async c =>
        {
            if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
                throw new BillingException(400, "currency must be a 3-letter ISO code");
            if (price <= 0) throw new BillingException(400, "price must be greater than zero");
            var code = currency.Trim().ToUpperInvariant();

            // I3: the plan must be one we offer.
            var offered = await LoadPlans(brands, c);
            if (!offered.Plans.Any(p => p.PlanId == planId))
                throw new BillingException(404, "Plan not found");

            var site = (await _client.Sites.ReadSite(cancellationToken: c)).Site;
            if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(409, $"{code} is the shop's base currency; the plan's own price is already in it");

            var product = (await _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: c)).Product;
            var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "Plan has no default price point");

            async Task<CurrencyPrice?> FindPrice(CancellationToken x)
            {
                for (var page = 1; page <= 10; page++)
                {
                    var r = await _client.ProductPricePoints.ListProductPricePoints(new Req.ProductPricePoints.ListProductPricePointsRequest
                    {
                        ProductId = planId,
                        CurrencyPrices = true,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: x);
                    var pp = r.PricePoints.FirstOrDefault(p => p.Id == pricePointId);
                    if (pp != null)
                        return pp.CurrencyPrices?.FirstOrDefault(cp => string.Equals(cp.Currency, code, StringComparison.OrdinalIgnoreCase));
                    if (r.PricePoints.Count < PerPage) return null;
                }
                return null;
            }

            var exact = (double)price;
            var existing = await _converge.Once($"currency:{planId}:{code}",
                async x =>
                {
                    var cp = await FindPrice(x);
                    return cp != null && cp.Price.HasValue && Math.Abs(cp.Price.Value - exact) < 1e-9 ? cp : null;
                },
                async x =>
                {
                    var current = await FindPrice(x);
                    if (current == null)
                    {
                        await _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice { Currency = code, Price = (int)Math.Round(price, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline },
                                },
                            },
                        }, cancellationToken: x);
                        current = await FindPrice(x);
                    }
                    if (current?.Id is not { } cpId) throw new BillingException(502, "The billing system did not store the currency price");
                    if (!(current.Price.HasValue && Math.Abs(current.Price.Value - exact) < 1e-9))
                    {
                        await _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = cpId, Price = exact } },
                            },
                        }, cancellationToken: x);
                    }
                    var after = await FindPrice(x);
                    if (after?.Price is not { } p || Math.Abs(p - exact) >= 1e-9)
                        throw new BillingException(422, "price not representable in that currency by the billing system");
                    return after;
                }, c);
            return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = (decimal)(existing.Price ?? exact) };
        }, ct, write: true);

    // ---------------------------------------------------------------- staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct) =>
        Run(async c =>
        {
            var sub = await ReadAny(id, c);
            if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired || sub.State == SubscriptionState.OnHold)
                throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed");
            if (!string.IsNullOrEmpty(sub.SnapDay?.ToString()))
                throw new BillingException(409, "This subscription uses calendar billing (snap day); its billing date cannot be pinned");
            var offset = SiteOffset(sub);
            var todaySite = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (date < todaySite) throw new BillingException(400, "The next billing date must be today or later");
            var target = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);

            bool Done(Subscription s) => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt) is { } at
                && DateOnly.FromDateTime(at.ToOffset(offset).DateTime) == date;

            var result = await _converge.Once($"sub:{id}:nextbilling:{date:yyyyMMdd}",
                async x => { var s = await ReadAny(id, x); return Done(s) ? s : null; },
                async x =>
                {
                    await _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                    }, cancellationToken: x);
                    var s = await ReadAny(id, x);
                    if (!Done(s)) throw new BillingException(502, "The billing system did not apply the next billing date");
                    return s;
                }, c);
            return await ToDto(result, true, c);
        }, ct, write: true);
}
