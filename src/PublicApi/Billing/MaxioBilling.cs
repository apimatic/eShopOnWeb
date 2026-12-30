using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio. Maxio is the only store: plan = product, brand = product family,
/// shopper = customer (reference <c>eshop-user:{name}</c>). Nothing is kept locally.
/// </summary>
public sealed class MaxioBilling
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBilling> _logger;
    private Site? _site;

    public MaxioBilling(MaxioAdvancedBillingClient client, Converge converge, MaxioSettings settings, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _converge = converge;
        _settings = settings;
        _logger = logger;
    }

    // ---------------------------------------------------------------- boundary

    /// <summary>
    /// Runs one endpoint's worth of Maxio calls on a total budget and turns every SDK failure into a
    /// <see cref="BillingException"/>. A write runs on the budget alone: a caller hanging up must not cut it.
    /// </summary>
    private async Task<T> Guard<T>(bool write, CancellationToken caller, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(write ? CancellationToken.None : caller);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.BudgetSeconds));
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested || write)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    private BillingException Translate(SdkException ex)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                {
                    _logger.LogError(ex, "Maxio returned an unreadable success body");
                    return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
                }
                if (status is 401 or 403)
                {
                    _logger.LogError("Maxio refused our credentials ({Status})", status);
                    return new BillingException(502, "The billing system is unavailable.", ex);
                }
                if (status == 429)
                {
                    _logger.LogWarning("Maxio rate limit reached");
                    return new BillingException(429, "The billing system is busy; try again shortly.", ex);
                }
                if (status is >= 400 and < 500)
                {
                    var reason = Describe(api);
                    _logger.LogWarning("Maxio answered {Status}: {Reason}", status, reason);
                    return new BillingException(status, reason, ex);
                }
                _logger.LogError(ex, "Maxio answered {Status}", status);
                return new BillingException(502, "The billing system failed to process the request.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new BillingException(502, "The billing system is unreachable.", ex);
            default:
                _logger.LogError(ex, "Maxio call failed");
                return new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    private static string Describe(ApiException api)
    {
        string? text = null;
        switch (api)
        {
            case ApiException<RawError> raw:
                text = Cut(raw.Error.ReadAsString());
                break;
            case ApiException<CreateProductError> e when e.Error.TryGetErrorListResponseModel(out var m): text = Join(m); break;
            case ApiException<CreateProductFamilyError> e when e.Error.TryGetErrorListResponseModel(out var m): text = Join(m); break;
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m): text = Join(m); break;
            case ApiException<UpdateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m): text = Join(m); break;
            case ApiException<PauseSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m): text = Join(m); break;
            case ApiException<ResumeSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m): text = Join(m); break;
            case ApiException<ReactivateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out var m): text = Join(m); break;
            case ApiException<CreateCustomerError> e when e.Error.TryGetRawError(out var r): text = Cut(r.ReadAsString()); break;
            case ApiException<CancelSubscriptionError> e when e.Error.TryGetRawError(out var r): text = Cut(r.ReadAsString()); break;
        }
        return string.IsNullOrWhiteSpace(text)
            ? $"The billing system rejected the request (HTTP {(int)api.StatusCode})."
            : text!;

        static string Join(ErrorListResponseModel m) => Cut(string.Join(" ", m.Errors));
        static string Cut(string s) => s.Length > 400 ? s[..400] : s;
    }

    // ---------------------------------------------------------------- keys & lookups

    private static string UserKey(string user) => "eshop-user:" + user.Trim().ToLowerInvariant();

    private static string Slug(string s)
    {
        var slug = Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length > 60 ? slug[..60].Trim('-') : slug;
    }

    private static bool IsLive(SubscriptionState? state) =>
        state is not null && !(state == SubscriptionState.Canceled || state == SubscriptionState.Expired || state == SubscriptionState.FailedToCreate);

    private async Task<Site> ReadSite(CancellationToken ct)
    {
        if (_site is { } cached) return cached;
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site
                   ?? throw new BillingException(502, "The billing system returned no site information.");
        _site = site;
        return site;
    }

    /// <summary>Every offered plan: the non-archived products that have a handle.</summary>
    private async Task<(List<Product> Plans, bool Truncated)> Offered(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PAGE_SIZE },
                cancellationToken: ct);
            foreach (var p in batch.Select(b => b.Product))
            {
                if (p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle)) plans.Add(p);
            }
            if (batch.Count < PAGE_SIZE) return (plans, false);
        }
        return (plans, true);
    }

    private async Task<Product> RequireOffered(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var (plans, truncated) = await Offered(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan.");
        throw new BillingException(404, $"'{handle}' is not a plan that can be subscribed to.");
    }

    private async Task<Customer?> FindCustomer(string key, CancellationToken ct)
    {
        try
        {
            var found = (await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = key },
                cancellationToken: ct)).Customer;
            return found is not null && found.Reference == key ? found : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct)).Subscription
                ?? throw new BillingException(502, "The billing system returned no subscription.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
    }

    /// <summary>Reads the subscription and answers 404 unless it belongs to the caller.</summary>
    private async Task<Subscription> Owned(int id, string user, CancellationToken ct)
    {
        var sub = await ReadSubscription(id, ct);
        if (sub.Customer?.Reference != UserKey(user))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.BalanceInCents,
        s.BalanceInCents is <= 0,
        s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);

    private static SubscriptionDto ToCheckedDto(Subscription s)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "The billing system did not report the subscription balance.");
        return ToDto(s);
    }

    // ---------------------------------------------------------------- shopper features

    public Task<PlanListDto> ListPlans(CancellationToken ct) => Guard(false, ct, async tok =>
    {
        var (plans, truncated) = await Offered(tok);
        return new PlanListDto(plans.Select(p => new PlanDto(p.Id, p.Handle, p.Name, p.PriceInCents, p.Interval,
            p.IntervalUnit?.Value, p.ProductFamily?.Name)).ToList(), truncated);
    });

    public Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct) => Guard(true, ct, async tok =>
    {
        var plan = await RequireOffered(planHandle, tok);
        var key = UserKey(user);

        var customer = await _converge.Once("customer:" + key,
            async t => await FindCustomer(key, t),
            async t =>
            {
                var local = user.Contains('@') ? user.Split('@')[0] : user;
                var email = user.Contains('@') ? user.Trim() : Slug(user) + "@example.invalid";
                return (await _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "-" : local,
                            LastName = string.IsNullOrWhiteSpace(local) ? "-" : local,
                            Email = email,
                            Reference = key
                        }
                    }
                }, cancellationToken: t)).Customer!;
            }, tok);

        var site = await ReadSite(tok);
        var collection = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var subKey = $"eshop-sub:{user.Trim().ToLowerInvariant()}:{plan.Handle}";

        var sub = await _converge.Once("sub:" + subKey,
            async t =>
            {
                var list = await _client.Customers.ListCustomerSubscriptions(
                    new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value },
                    cancellationToken: t);
                return list.Select(x => x.Subscription)
                    .FirstOrDefault(s => s is not null && s.Product?.Handle == plan.Handle && IsLive(s.State));
            },
            async t => (await _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        PaymentCollectionMethod = collection,
                        Reference = subKey
                    }
                }
            }, cancellationToken: t)).Subscription!, tok);

        return ToDto(await ReadSubscription(sub.Id!.Value, tok));
    });

    public Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct) => Guard(false, ct, async tok =>
        ToCheckedDto(await Owned(id, user, tok)));

    private Task<SubscriptionDto> Transition(string user, int id, string verb, Func<Subscription, bool> done,
        Func<Subscription, string?> precondition, Func<CancellationToken, Task> act, CancellationToken ct) => Guard(true, ct, async tok =>
    {
        var current = await Owned(id, user, tok);
        if (precondition(current) is { } refusal) throw new BillingException(409, refusal);
        var result = await _converge.Once($"{verb}:{id}",
            async t =>
            {
                var s = await ReadSubscription(id, t);
                return done(s) ? s : null;
            },
            async t =>
            {
                await act(t);
                return await ReadSubscription(id, t);
            }, tok);
        return ToDto(result);
    });

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) => Transition(user, id, "pause",
        s => s.State == SubscriptionState.OnHold,
        s => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired ? "A cancelled subscription cannot be paused." : null,
        t => _client.SubscriptionStatus.PauseSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
        ct);

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) => Transition(user, id, "resume",
        s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing || s.State == SubscriptionState.PastDue || s.State == SubscriptionState.SoftFailure,
        s => s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired ? "The subscription is cancelled; restart it instead." : null,
        t => _client.SubscriptionStatus.ResumeSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
        ct);

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) => Transition(user, id, "cancel",
        s => s.State == SubscriptionState.Canceled,
        _ => null,
        t => _client.SubscriptionStatus.CancelSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
        ct);

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) => Transition(user, id, "restart",
        s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing || s.State == SubscriptionState.PastDue,
        s => s.State == SubscriptionState.OnHold ? "The subscription is paused; resume it instead." : null,
        t => _client.SubscriptionStatus.ReactivateSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true }
            },
            new RequestOptions { MaxRetries = 0 }, t),
        ct);

    public Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct) => Guard(true, ct, async tok =>
    {
        var plan = await RequireOffered(planHandle, tok);
        await Owned(id, user, tok);
        var result = await _converge.Once($"switch:{id}:{plan.Handle}",
            async t =>
            {
                var s = await ReadSubscription(id, t);
                return s.Product?.Handle == plan.Handle ? s : null;
            },
            async t =>
            {
                await _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, cancellationToken: t);
                var s = await ReadSubscription(id, t);
                if (s.Product?.Handle != plan.Handle)
                    throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
                return s;
            }, tok);
        return ToDto(result);
    });

    public Task<UsageDayDto> UsageForDay(string user, int id, string? date, CancellationToken ct) => Guard(false, ct, async tok =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar day in the form YYYY-MM-DD.");
        await Owned(id, user, tok);

        var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id },
            cancellationToken: tok);
        var truncated = false;
        var result = new List<ComponentUsageDto>();
        var since = new DateTimeOffset(day, TimeSpan.Zero);
        var until = since.AddDays(1);
        foreach (var comp in comps.Select(c => c.Component).Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent))
        {
            var rows = new List<Usage>();
            var page = 1;
            for (; page <= MAX_PAGES; page++)
            {
                var batch = await _client.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdCloneComponentPricePoint.Int(comp!.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PAGE_SIZE
                    }, cancellationToken: tok);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u is not null) rows.Add(u);
                }
                if (batch.Count < PAGE_SIZE) break;
            }
            if (page > MAX_PAGES) truncated = true;

            var onDay = rows.Where(u => u.CreatedAt is null || u.CreatedAt.Value.Date == day.Date).ToList();
            decimal total = 0;
            var dtos = new List<UsageRowDto>();
            foreach (var u in onDay)
            {
                string? q = null;
                if (u.Quantity is { } qty)
                {
                    if (qty.TryGetInt(out var qi)) { total += qi; q = qi.ToString(CultureInfo.InvariantCulture); }
                    else if (qty.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out var qd)) { total += qd; q = qs; }
                }
                dtos.Add(new UsageRowDto(u.Id, u.CreatedAt, q, u.Memo));
            }
            result.Add(new ComponentUsageDto(comp!.ComponentId, comp.Name, comp.UnitName, total, dtos));
        }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    });

    // ---------------------------------------------------------------- staff features

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, IReadRepository<CatalogBrand> brands, CancellationToken ct) => Guard(true, ct, async tok =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice is null or <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "A brand is required.");
        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        var catalog = await brands.ListAsync(tok);
        var match = catalog.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? catalog.FirstOrDefault(b => b.Id.ToString(CultureInfo.InvariantCulture) == brand.Trim());
        if (match is null) throw new BillingException(400, $"'{brand}' is not a brand in the catalog.");

        var familyHandle = $"eshop-brand-{match.Id}";
        var family = await _converge.Once("family:" + familyHandle,
            async t =>
            {
                var list = await _client.ProductFamilies.ListProductFamilies(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t);
                return list.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle);
            },
            async t => (await _client.ProductFamilies.CreateProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = match.Brand, Handle = familyHandle } }
                }, cancellationToken: t)).ProductFamily!, tok);

        var cents = (long)decimal.Round(monthlyPrice.Value * 100m);
        var handle = $"b{match.Id}-{slug}";
        var product = await _converge.Once("plan:" + handle,
            async t =>
            {
                try
                {
                    var p = (await _client.Products.ReadProductByHandle(
                        new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)).Product;
                    if (p is null) return null;
                    if (p.PriceInCents != cents)
                        throw new BillingException(409, $"A plan '{handle}' already exists with a different price.");
                    return p;
                }
                catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
            },
            async t => (await _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle
                    }
                }
            }, cancellationToken: t)).Product!, tok);

        return new PlanDto(product.Id, product.Handle, product.Name, product.PriceInCents, product.Interval, product.IntervalUnit?.Value, match.Brand);
    });

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Guard(true, ct, async tok =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter code.");
        if (price is null or <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (price != decimal.Truncate(price.Value))
            throw new BillingException(400, "price must be a whole number of currency units.");
        var cur = currency.Trim().ToUpperInvariant();

        var (plans, truncated) = await Offered(tok);
        var plan = plans.FirstOrDefault(p => p.Id == planId);
        if (plan is null)
            throw truncated ? new BillingException(503, "The plan catalog is too large to verify the plan.")
                            : new BillingException(404, $"Plan {planId} not found.");
        if (plan.DefaultProductPricePointId is not { } pricePointId)
            throw new BillingException(409, "The plan has no default price point to price.");

        var site = await ReadSite(tok);
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(cur, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"{cur} is not a currency enabled for this billing site.");
        var wanted = (double)price.Value;

        async Task<CurrencyPrice?> Existing(CancellationToken t)
        {
            var pp = (await _client.ProductPricePoints.ReadProductPricePoint(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = ProductId.Int(planId),
                    PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
                    CurrencyPrices = true
                }, cancellationToken: t)).PricePoint;
            return pp?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));
        }

        var done = await _converge.Once($"currency:{planId}:{cur}",
            async t => await Existing(t) is { } e && e.Price == wanted ? e : null,
            async t =>
            {
                var existing = await Existing(t);
                if (existing?.Id is { } existingId)
                {
                    var upd = await _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = wanted }]
                            }
                        }, cancellationToken: t);
                    return upd.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase))
                           ?? new CurrencyPrice { Currency = cur, Price = wanted };
                }
                var created = await _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = cur, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: t);
                return created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase))
                       ?? new CurrencyPrice { Currency = cur, Price = wanted };
            }, tok);

        return new CurrencyPriceDto(planId, cur, (decimal)(done.Price ?? wanted));
    });

    public Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Guard(true, ct, async tok =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar day in the form YYYY-MM-DD.");
        if (day.Date < DateTime.UtcNow.Date)
            throw new BillingException(400, "The next billing date cannot be in the past.");

        var current = await ReadSubscription(id, tok);
        if (current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription in state '{current.State?.Value}' will not be billed; its next billing date cannot be set.");

        static bool OnDay(Subscription s, DateTime d) => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt)?.Date == d.Date;

        var result = await _converge.Once($"nbd:{id}:{day:yyyy-MM-dd}",
            async t =>
            {
                var s = await ReadSubscription(id, t);
                return OnDay(s, day) ? s : null;
            },
            async t =>
            {
                await _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { NextBillingAt = new DateTimeOffset(day.Date.AddHours(12), TimeSpan.Zero) }
                    }
                }, cancellationToken: t);
                var s = await ReadSubscription(id, t);
                if (!OnDay(s, day))
                    throw new BillingException(502, "The billing system did not apply the next billing date.");
                return s;
            }, tok);
        return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ToDto(result));
    });
}
