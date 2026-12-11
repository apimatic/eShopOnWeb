using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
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
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record VisiblePlans(IReadOnlyList<Product> Plans, bool Truncated);

public record UsageEntry(long? Id, DateTimeOffset? At, decimal Quantity, string? Memo);

public record ComponentUsage(int ComponentId, string? Handle, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageEntry> Entries);

public record DayUsage(DateOnly Date, IReadOnlyList<ComponentUsage> Components, bool Truncated);

/// <summary>All Maxio calls of the subscription features. Maxio is the system of record; nothing is cached or stored locally.</summary>
public sealed class MaxioBillingService
{
    private const int MaxPages = 50;
    private const int PageSize = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly SemaphoreSlim _gate = new(4, 4);

    public MaxioBillingService(MaxioAdvancedBillingClient client, Converge converge, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _logger = logger;
    }

    // ---------- plumbing ----------

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work)
    {
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex);
        }
    }

    private async Task<T> Call<T>(string operation, Func<Task<T>> call)
    {
        await _gate.WaitAsync();
        try
        {
            var result = await call();
            _logger.LogInformation("Maxio {Operation} ok", operation);
            return result;
        }
        catch (Exception ex)
        {
            var translated = Translate(ex);
            _logger.LogWarning("Maxio {Operation} failed: {Status} {Reason}", operation, translated.StatusCode, translated.Message);
            throw translated;
        }
        finally { _gate.Release(); }
    }

    private static string Join(ErrorListResponse1 l) => string.Join("; ", l.Errors);

    internal static BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case BillingException b: return b;
            case ApiException<RawError> e: return FromStatus(e.StatusCode, RawMessage(e.Error));
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l): return FromStatus(e.StatusCode, Join(l));
            case ApiException<UpdateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l): return FromStatus(e.StatusCode, Join(l));
            case ApiException<PauseSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l): return FromStatus(e.StatusCode, Join(l));
            case ApiException<ResumeSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l): return FromStatus(e.StatusCode, Join(l));
            case ApiException<ReactivateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l): return FromStatus(e.StatusCode, Join(l));
            case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponse1(out var l): return FromStatus(e.StatusCode, Join(l));
            case ApiException<CreateProductError> e when e.Error.TryGetErrorListResponse1(out var l): return FromStatus(e.StatusCode, Join(l));
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetCancelSubscriptionErrorResponse(out var c) && c.TryGetErrorListResponse1(out var l):
                return FromStatus(e.StatusCode, Join(l));
            case ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponse1(out var c):
                return FromStatus(e.StatusCode, c.ToString() ?? "Maxio refused the customer");
            case ApiException<CreateProductCurrencyPricesError> e when e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null:
                return FromStatus(e.StatusCode, string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")));
            case ApiException<UpdateProductCurrencyPricesError> e when e.Error.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null:
                return FromStatus(e.StatusCode, string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}")));
            case ResponseDeserializationException r:
                return (int)r.StatusCode < 400
                    ? new BillingException(502, "Maxio answered with a response the app could not read")
                    : FromStatus(r.StatusCode, "Maxio refused the request");
            case ApiException a: return FromStatus(a.StatusCode, "Maxio refused the request");
            case SdkTimeoutException: return new BillingException(504, "Maxio did not answer in time; the outcome is unknown, retry the same request");
            case SdkConnectionException: return new BillingException(502, "Maxio could not be reached; the outcome is unknown, retry the same request");
            case AuthSchemeException: return new BillingException(502, "The billing provider credentials are not accepted");
            case OperationCanceledException: return new BillingException(504, "The billing call took too long; the outcome is unknown, retry the same request");
            default: return new BillingException(502, "Unexpected billing provider failure");
        }
    }

    private static BillingException FromStatus(HttpStatusCode status, string message)
    {
        var s = (int)status;
        return s switch
        {
            404 => new BillingException(404, message),
            401 or 403 => new BillingException(502, "The billing provider rejected the app's credentials"),
            429 => new BillingException(503, "The billing provider is busy; try again shortly"),
            >= 400 and < 500 => new BillingException(422, message),
            _ => new BillingException(502, "The billing provider failed: " + message),
        };
    }

    private static string RawMessage(RawError raw)
    {
        string body;
        try { body = raw.ReadAsString(); }
        catch { return "Maxio refused the request"; }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("errors", out var errors))
                {
                    if (errors.ValueKind == JsonValueKind.Array) return string.Join("; ", errors.EnumerateArray().Select(x => x.ToString()));
                    return errors.ToString();
                }
                if (root.TryGetProperty("error", out var err)) return err.ToString();
            }
        }
        catch (JsonException) { }
        body = body.Trim();
        return body.Length is 0 or > 200 || body.StartsWith('<') ? "Maxio refused the request" : body;
    }

    private static BillingException NotFound() => new(404, "Subscription not found");

    // ---------- plans (features 1, 2, 6) ----------

    /// <summary>Non-archived plans that have a public signup page; the set a shopper may subscribe to.</summary>
    public Task<VisiblePlans> ListVisiblePlans() => Bounded(ct => ListVisiblePlansAsync(ct));

    private async Task<VisiblePlans> ListVisiblePlansAsync(CancellationToken ct)
    {
        var result = new List<Product>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Call("ListProducts", () => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            foreach (var item in batch)
            {
                var p = item.Product;
                // A plan can be subscribed to while it is not archived and has a handle to subscribe by.
                if (p is { ArchivedAt: null, Handle: not null })
                    result.Add(p);
            }
            if (batch.Count < PageSize) { truncated = false; break; }
        }
        return new VisiblePlans(result, truncated);
    }

    private async Task<Product> RequireVisiblePlan(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required");
        var plans = await ListVisiblePlansAsync(ct);
        var plan = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal));
        if (plan != null) return plan;
        if (plans.Truncated)
            throw new BillingException(503, "The plan catalogue is too large to validate this plan handle");
        throw new BillingException(422, $"'{planHandle}' is not a plan you can subscribe to");
    }

    // ---------- subscriptions ----------

    private static bool Is(Subscription s, params SubscriptionState[] states) =>
        s.State != null && states.Any(x => x == s.State);

    private static bool IsLive(Subscription s) =>
        s.State != null && !Is(s, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate);

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Call("ReadSubscription", () => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription");
    }

    private async Task<Subscription> ReadSubOr404(int id, CancellationToken ct)
    {
        try { return await ReadSub(id, ct); }
        catch (BillingException b) when (b.StatusCode == 404) { throw NotFound(); }
    }

    private async Task<Subscription> OwnedSub(string user, int id, CancellationToken ct)
    {
        var sub = await ReadSubOr404(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw NotFound();
        return sub;
    }

    private Task<Customer> EnsureCustomer(string user, CancellationToken ct) =>
        _converge.Once<Customer>("customer:" + user,
            async c =>
            {
                try
                {
                    var r = await Call("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                        new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: c));
                    return r.Customer is { } cu && string.Equals(cu.Reference, user, StringComparison.Ordinal) ? cu : null;
                }
                catch (BillingException b) when (b.StatusCode == 404) { return null; }
            },
            async c =>
            {
                var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
                var r = await Call("CreateCustomer", () => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                                LastName = "Shopper",
                                Email = user.Contains('@') ? user : $"{Uri.EscapeDataString(user)}@example.invalid",
                                Reference = user,
                            }
                        }
                    }, cancellationToken: c));
                return r.Customer ?? throw new BillingException(502, "Maxio returned no customer");
            }, ct);

    public Task<Subscription> Subscribe(string user, string? planHandle) => Bounded(async ct =>
    {
        var plan = await RequireVisiblePlan(planHandle, ct);
        var handle = plan.Handle!;
        var customer = await EnsureCustomer(user, ct);
        if (customer.Id is null) throw new BillingException(502, "Maxio returned a customer without an id");
        var customerId = customer.Id.Value;

        return await _converge.Once<Subscription>($"subscribe:{user}:{handle}",
            async c =>
            {
                var list = await Call("ListCustomerSubscriptions", () => _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c));
                return list.Select(x => x.Subscription)
                    .FirstOrDefault(s => s != null && IsLive(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal));
            },
            async c =>
            {
                var site = (await Call("ReadSite", () => _client.Sites.ReadSite(cancellationToken: c))).Site;
                var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
                var r = await Call("CreateSubscription", () => _client.Subscriptions.CreateSubscription(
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
                    }, cancellationToken: c));
                return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription");
            }, ct);
    });

    public Task<Subscription> GetSubscription(string user, int id) => Bounded(ct => OwnedSub(user, id, ct));

    private Task<Subscription> Transition(string user, int id, string action, Func<Subscription, bool> done,
        Func<Subscription, bool> eligible, string ineligibleReason, Func<CancellationToken, Task> perform) => Bounded(async ct =>
    {
        await OwnedSub(user, id, ct);
        return await _converge.Once<Subscription>($"{action}:{id}",
            async c => { var s = await ReadSub(id, c); return done(s) ? s : null; },
            async c =>
            {
                var current = await ReadSub(id, c);
                if (!eligible(current))
                    throw new BillingException(409, $"{ineligibleReason} (state: {current.State?.Value ?? "unknown"})");
                await perform(c);
                var after = await ReadSub(id, c);
                if (!done(after))
                    throw new BillingException(502, "Maxio did not apply the change");
                return after;
            }, ct);
    });

    public Task<Subscription> Pause(string user, int id) => Transition(user, id, "pause",
        s => Is(s, SubscriptionState.OnHold, SubscriptionState.Paused),
        s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
        "Only an active or trialing subscription can be paused",
        c => Call("PauseSubscription", () => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)));

    public Task<Subscription> Resume(string user, int id) => Transition(user, id, "resume",
        s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
        s => Is(s, SubscriptionState.OnHold, SubscriptionState.Paused),
        "Only a paused subscription can be resumed",
        c => Call("ResumeSubscription", () => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)));

    public Task<Subscription> Cancel(string user, int id) => Transition(user, id, "cancel",
        s => Is(s, SubscriptionState.Canceled),
        s => !Is(s, SubscriptionState.Expired, SubscriptionState.FailedToCreate),
        "This subscription cannot be cancelled",
        c => Call("CancelSubscription", () => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)));

    public Task<Subscription> Restart(string user, int id) => Transition(user, id, "restart",
        s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
        s => Is(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded, SubscriptionState.Expired),
        "Only a cancelled subscription can be restarted",
        c => Call("ReactivateSubscription", () => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, cancellationToken: c)));

    public Task<Subscription> Switch(string user, int id, string? planHandle) => Bounded(async ct =>
    {
        var plan = await RequireVisiblePlan(planHandle, ct);
        var handle = plan.Handle!;
        await OwnedSub(user, id, ct);
        return await _converge.Once<Subscription>($"switch:{id}:{handle}",
            async c =>
            {
                var s = await ReadSub(id, c);
                return string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal) ? s : null;
            },
            async c =>
            {
                var current = await ReadSub(id, c);
                if (Is(current, SubscriptionState.Active, SubscriptionState.Trialing))
                {
                    await Call("MigrateSubscriptionProduct", () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                            }
                        }, cancellationToken: c));
                }
                else
                {
                    await Call("UpdateSubscription", () => _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                        }, cancellationToken: c));
                }
                var after = await ReadSub(id, c);
                if (!string.Equals(after.Product?.Handle, handle, StringComparison.Ordinal))
                    throw new BillingException(502, "Maxio did not move the subscription to the new plan");
                return after;
            }, ct);
    });

    // ---------- usage (feature 7) ----------

    public Task<DayUsage> UsageForDay(string user, int id, DateOnly date) => Bounded(async ct =>
    {
        await OwnedSub(user, id, ct);
        var comps = await Call("ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(x => x.Component)
            .Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent).ToList();

        var truncated = false;
        var result = new List<ComponentUsage>();
        var since = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(date.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        foreach (var comp in metered)
        {
            var componentId = comp!.ComponentId!.Value;
            var entries = new List<UsageEntry>();
            var complete = false;
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await Call("ListUsages", () => _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct));
                foreach (var b in batch)
                {
                    var u = b.Usage;
                    if (u?.CreatedAt is not { } at) continue;
                    // CreatedAt carries the site's offset, so its calendar date is the site-local day.
                    if (DateOnly.FromDateTime(at.DateTime) == date)
                        entries.Add(new UsageEntry(u.Id, at, QuantityOf(u.Quantity), u.Memo));
                }
                if (batch.Count < PageSize) { complete = true; break; }
            }
            if (!complete) truncated = true;
            result.Add(new ComponentUsage(componentId, comp.ComponentHandle, comp.Name, comp.UnitName,
                entries.Sum(e => e.Quantity), entries));
        }
        return new DayUsage(date, result, truncated);
    });

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------- staff: plans (features 8, 9) ----------

    private static string Slug(string name) =>
        Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public Task<Product> CreatePlan(string? name, decimal monthlyPrice, int brandId) => Bounded(async ct =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required");
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(422, "name must contain letters or digits");
        var cents = decimal.Round(monthlyPrice * 100m, 0, MidpointRounding.AwayFromZero);
        if (monthlyPrice <= 0 || cents <= 0 || cents > int.MaxValue) throw new BillingException(422, "monthlyPrice must be greater than zero");
        var brandTag = brandId.ToString(CultureInfo.InvariantCulture);
        var planName = name.Trim();

        async Task<Product?> Find(CancellationToken c)
        {
            try
            {
                var r = await Call("ReadProductByHandle", () => _client.Products.ReadProductByHandle(
                    new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c));
                var p = r.Product;
                if (p == null || !string.Equals(p.Handle, handle, StringComparison.Ordinal)) return null;
                if (p.AccountingCode != brandTag || p.PriceInCents != (long)cents || p.ArchivedAt != null)
                    throw new BillingException(409, $"A plan with handle '{handle}' already exists with different details");
                return p;
            }
            catch (BillingException b) when (b.StatusCode == 404) { return null; }
        }

        return await _converge.Once<Product>("plan:" + handle, Find, async c =>
        {
            var fams = await Call("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: c));
            var fam = fams.Select(f => f.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null).OrderBy(f => f!.Id).FirstOrDefault()
                ?? throw new BillingException(409, "No product family is configured in Maxio to hold new plans");

            Task<ProductResponse> Create(bool signupPage) => Call("CreateProduct", () => _client.Products.CreateProduct(
                new CreateProductRequest
                {
                    ProductFamilyId = fam.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = planName,
                            Description = planName,
                            Handle = handle,
                            AccountingCode = brandTag,
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            AutoCreateSignupPage = signupPage ? true : null,
                        }
                    }
                }, cancellationToken: c));
            var created = await Create(false);
            return created.Product ?? throw new BillingException(502, "Maxio returned no product");
        }, ct);
    });

    public Task<IReadOnlyList<CurrencyPrice>> SetCurrencyPrice(int planId, string? currency, decimal price) => Bounded<IReadOnlyList<CurrencyPrice>>(async ct =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required");
        var code = currency.Trim().ToUpperInvariant();
        if (price <= 0) throw new BillingException(422, "price must be greater than zero");

        Product product;
        try
        {
            product = (await Call("ReadProduct", () => _client.Products.ReadProduct(
                new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product
                ?? throw new BillingException(404, "Plan not found");
        }
        catch (BillingException b) when (b.StatusCode == 404) { throw new BillingException(404, "Plan not found"); }
        if (product.ArchivedAt != null) throw new BillingException(409, "The plan is archived");
        if (product.DefaultProductPricePointId is not { } ppId)
            throw new BillingException(409, "The plan has no default price point");

        var site = (await Call("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site?.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is already the plan's primary currency");

        ProductPricePoint? pp = null;
        for (var page = 1; page <= MaxPages && pp == null; page++)
        {
            var batch = await Call("ListProductPricePoints", () => _client.ProductPricePoints.ListProductPricePoints(
                new ListProductPricePointsRequest { ProductId = planId, CurrencyPrices = true, Page = page, PerPage = PageSize }, cancellationToken: ct));
            pp = batch.PricePoints.FirstOrDefault(x => x.Id == ppId);
            if (batch.PricePoints.Count < PageSize) break;
        }
        if (pp == null) throw new BillingException(502, "The plan's default price point could not be read");
        if (pp.Type == PricePointType.Custom) throw new BillingException(409, "A custom price point cannot be priced in another currency");
        if (pp.TrialPriceInCents is > 0 || pp.InitialChargeInCents is > 0)
            throw new BillingException(422, "Plans with a trial price or initial charge are not supported by this endpoint");

        var existing = pp.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase)
                                                              && x.Role == CurrencyPriceRole.Baseline);
        CurrencyPricesResponse response;
        if (existing?.Id is { } existingId)
        {
            response = await Call("UpdateProductCurrencyPrices", () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = ppId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existingId, Price = (double)price } }
                    }
                }, cancellationToken: ct));
        }
        else
        {
            if (price != decimal.Truncate(price))
                throw new BillingException(422, "A new currency price must be a whole number of currency units");
            response = await Call("CreateProductCurrencyPrices", () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[]
                        {
                            new CreateProductCurrencyPrice { Currency = code, Price = (int)price, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: ct));
        }
        return response.CurrencyPrices;
    });

    // ---------- staff: next billing date (feature 10) ----------

    public Task<Subscription> SetNextBillingDate(int id, DateOnly date) => Bounded(async ct =>
    {
        var sub = await ReadSubOr404(id, ct);
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"Only an active or trialing subscription is billed on a date (state: {sub.State?.Value ?? "unknown"})");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date <= today) throw new BillingException(422, "The next billing date must be after today");

        bool Matches(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date;

        return await _converge.Once<Subscription>($"nextbilling:{id}:{date:yyyy-MM-dd}",
            async c => { var s = await ReadSub(id, c); return Matches(s) ? s : null; },
            async c =>
            {
                var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
                await Call("UpdateSubscription", () => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, cancellationToken: c));
                var after = await ReadSub(id, c);
                if (!Matches(after)) throw new BillingException(502, "Maxio did not store the next billing date");
                return after;
            }, ct);
    });
}
