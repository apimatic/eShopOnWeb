using System;
using System.Collections.Concurrent;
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
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// All Maxio calls of the billing endpoints. Maxio is the system of record; nothing is stored locally.
/// A shopper is the Maxio customer whose reference is the JWT user name.
/// </summary>
public class MaxioBillingService
{
    private const int PER_PAGE = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(75);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public MaxioBillingService(MaxioAdvancedBillingClient client, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>Runs Maxio work under the call budget and turns SDK failures into BillingException.</summary>
    private Task<T> Run<T, TErr>(CancellationToken ct, Func<CancellationToken, Task<T>> call, Func<TErr, string?>? reason = null)
        where TErr : ApiError
        => RunCore(ct, call, ex => ex is ApiException<TErr> typed ? Translate(typed.StatusCode, reason?.Invoke(typed.Error), ex) : null);

    private Task<T> Run<T>(CancellationToken ct, Func<CancellationToken, Task<T>> call)
        => RunCore(ct, call, _ => null);

    private async Task<T> RunCore<T>(CancellationToken ct, Func<CancellationToken, Task<T>> call, Func<Exception, BillingException?> typed)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (Exception ex) when (typed(ex) is not null)
        {
            throw typed(ex)!;
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex.StatusCode, Trim(ex.Error.ReadAsString()), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned a response that could not be read (HTTP {Status})", (int)ex.StatusCode);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    private static string? Trim(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private BillingException Translate(System.Net.HttpStatusCode status, string? reason, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered HTTP {Status}: {Reason}", code, reason);
        return code switch
        {
            404 => new BillingException(404, "Not found.", inner),
            401 or 403 => new BillingException(502, "The billing system rejected the application's credentials.", inner),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", inner),
            >= 400 and < 500 => new BillingException(code, string.IsNullOrWhiteSpace(reason) ? "The billing system refused the request." : $"The billing system refused the request: {reason}", inner),
            _ => new BillingException(502, "The billing system failed to process the request.", inner),
        };
    }

    private static string? ListReason(ErrorListResponseModel? m) => m == null ? null : string.Join("; ", m.Errors);

    private static string? ErrorsOf(ErrorListResponseModel? m) => ListReason(m);

    private static string? RawReason(ApiError e) => e.TryGetRawError(out var raw) ? Trim(raw.ReadAsString()) : null;

    private static bool Retryable(BillingException ex) => ex.Status is >= 400 and < 600 and not 401 and not 403;

    /// <summary>Callers of one key take turns; the provider's own record settles everything else.</summary>
    private async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find, Func<CancellationToken, Task<T>> write, CancellationToken ct)
        where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return done;
            try
            {
                return await write(ct);
            }
            catch (BillingException ex) when (Retryable(ex))
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }

    // ---------------------------------------------------------------- customers

    private static bool SameName(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private async Task<Customer?> FindCustomer(string name, CancellationToken ct)
    {
        try
        {
            var r = await Run<CustomerResponse>(ct, t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = name }, cancellationToken: t));
            return r.Customer is { } c && SameName(c.Reference, name) ? c : null;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private Task<Customer> EnsureCustomer(string name, CancellationToken ct)
    {
        return Once("customer:" + name.ToLowerInvariant(), t => FindCustomer(name, t), async t =>
        {
            if (!name.Contains('@'))
                throw new BillingException(422, "A billing account needs an e-mail address as the user name.");
            var local = name[..name.IndexOf('@')];
            var r = await Run<CustomerResponse, CreateCustomerError>(t,
                tt => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                            LastName = "Shopper",
                            Email = name,
                            Reference = name,
                        }
                    }
                }, cancellationToken: tt),
                e => e.TryGetCustomerErrorResponseModel(out var m) ? m.ToString() : RawReason(e));
            return r.Customer ?? throw new BillingException(502, "The billing system returned no customer.");
        }, ct);
    }

    // ---------------------------------------------------------------- plans

    private static bool Offered(Product p) => p.ArchivedAt == null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle) && p.Id != null;

    private static PlanDto ToPlan(Product p) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, (p.PriceInCents ?? 0) / 100m, p.ProductFamily?.Name);

    private async Task<(List<Product> Products, bool Truncated)> LoadPlans(CancellationToken ct)
    {
        const int maxPages = 50;
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            var items = await Run<IReadOnlyList<ProductResponse>>(ct, t => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: t));
            foreach (var p in items.Select(i => i.Product))
                if (p != null && Offered(p)) all.Add(p);
            if (items.Count < PER_PAGE) return (all, false);
            if (page >= maxPages) return (all, true);
        }
    }

    public async Task<PlanListResponse> ListPlans(CancellationToken ct)
    {
        var (products, truncated) = await LoadPlans(ct);
        return new PlanListResponse(products.Select(ToPlan).ToList(), truncated);
    }

    private async Task<Product> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (products, _) = await LoadPlans(ct);
        return products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw new BillingException(422, $"Plan '{handle}' is not a plan that can be subscribed to.");
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Run<SubscriptionResponse>(ct, t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t));
        return r.Subscription ?? throw new BillingException(404, "Not found.");
    }

    private async Task<Subscription> ReadOwned(string caller, int id, CancellationToken ct)
    {
        var customer = await FindCustomer(caller, ct) ?? throw new BillingException(404, "Not found.");
        var sub = await ReadSub(id, ct);
        if (sub.Customer?.Id == null || sub.Customer.Id != customer.Id)
            throw new BillingException(404, "Not found.");
        return sub;
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        var (paid, due) = await ComputePaid(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.Product?.Handle, s.Product?.Name, s.State?.ToString(), paid, due,
            s.NextAssessmentAt, s.CanceledAt);
    }

    private async Task<(bool Paid, decimal Due)> ComputePaid(Subscription s, CancellationToken ct)
    {
        // The balance and the open invoices describe the same debt: take the larger, never the sum.
        decimal due = 0;
        if (s.BalanceInCents is > 0) due = s.BalanceInCents.Value / 100m;
        decimal invoiced = 0;
        const int maxPages = 20;
        var settled = false;
        for (var page = 1; page <= maxPages; page++)
        {
            var r = await Run<ListInvoicesResponse>(ct, t => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PER_PAGE
            }, cancellationToken: t));
            var owed = false;
            foreach (var inv in r.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0)
                {
                    owed = true;
                    invoiced += d;
                }
            }
            if (owed || r.Invoices.Count < PER_PAGE) { settled = true; break; }
        }
        if (!settled)
            throw new BillingException(502, "Could not determine the payment status of the subscription.");
        due = Math.Max(due, invoiced);
        return (due <= 0, due);
    }

    public async Task<SubscriptionDto> Subscribe(string caller, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlan(planHandle, ct);
        var customer = await EnsureCustomer(caller, ct);
        var reference = $"eshop:{caller.ToLowerInvariant()}:{plan.Handle}";

        var site = (await Run<SiteResponse>(ct, t => _client.Sites.ReadSite(cancellationToken: t))).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Invoice : CollectionMethod.Remittance;

        var sub = await Once("sub:" + reference, async t =>
        {
            try
            {
                var r = await Run<SubscriptionResponse, FindSubscriptionError>(t, tt => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: tt));
                return r.Subscription is { } s && s.Reference == reference ? s : null;
            }
            catch (BillingException ex) when (ex.Status == 404)
            {
                return null;
            }
        }, async t =>
        {
            var r = await Run<SubscriptionResponse, CreateSubscriptionError>(t, tt => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        PaymentCollectionMethod = method,
                        Reference = reference,
                    }
                }
            }, cancellationToken: tt), e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : RawReason(e));
            return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        }, ct);

        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "You already had a subscription to this plan and cancelled it; restart it instead.");
        return await ToDto(sub, ct);
    }

    public async Task<SubscriptionDto> GetSubscription(string caller, int id, CancellationToken ct)
        => await ToDto(await ReadOwned(caller, id, ct), ct);

    private async Task<SubscriptionDto> Transition(string caller, int id, Func<Subscription, bool> done, Func<Subscription, string?> refuse,
        Func<CancellationToken, Task<SubscriptionResponse>> call, CancellationToken ct)
    {
        var turn = _turns.GetOrAdd("subscription:" + id, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            var sub = await ReadOwned(caller, id, ct);
            if (done(sub)) return await ToDto(sub, ct);
            if (refuse(sub) is { } why) throw new BillingException(409, why);
            try
            {
                var r = await call(ct);
                return await ToDto(r.Subscription ?? await ReadSub(id, ct), ct);
            }
            catch (BillingException ex) when (Retryable(ex))
            {
                var again = await ReadSub(id, ct);
                if (done(again)) return await ToDto(again, ct);   // it landed anyway
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }

    public Task<SubscriptionDto> Pause(string caller, int id, CancellationToken ct) =>
        Transition(caller, id,
            s => s.State == SubscriptionState.OnHold,
            s =>
            {
                if (s.State != SubscriptionState.Active && s.State != SubscriptionState.Trialing)
                    return $"A subscription that is {s.State} cannot be paused.";
                if (s.NextAssessmentAt is { } n && n - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                    return "A subscription cannot be paused within 24 hours of its next billing.";
                return null;
            },
            t => Run<SubscriptionResponse, PauseSubscriptionError>(t, tt => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: tt),
                e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : RawReason(e)), ct);

    public Task<SubscriptionDto> Resume(string caller, int id, CancellationToken ct) =>
        Transition(caller, id,
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
            s => s.State == SubscriptionState.OnHold ? null : $"A subscription that is {s.State} cannot be resumed.",
            t => Run<SubscriptionResponse, ResumeSubscriptionError>(t, tt => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: tt),
                e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : RawReason(e)), ct);

    public Task<SubscriptionDto> Cancel(string caller, int id, CancellationToken ct) =>
        Transition(caller, id,
            s => s.State == SubscriptionState.Canceled,
            s => s.State == SubscriptionState.Expired ? "An expired subscription cannot be cancelled." : null,
            t => Run<SubscriptionResponse, CancelSubscriptionError>(t, tt => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: tt),
                e => e.TryGetCancelSubscriptionErrorResponse(out var m) ? m.ToString() : RawReason(e)), ct);

    public Task<SubscriptionDto> Restart(string caller, int id, CancellationToken ct) =>
        Transition(caller, id,
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
            s => s.State == SubscriptionState.Canceled ? null : $"Only a cancelled subscription can be restarted (this one is {s.State}).",
            t => Run<SubscriptionResponse, ReactivateSubscriptionError>(t, tt => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: tt),
                e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : RawReason(e)), ct);

    public async Task<SubscriptionDto> Switch(string caller, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlan(planHandle, ct);
        var turn = _turns.GetOrAdd("subscription:" + id, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            var sub = await ReadOwned(caller, id, ct);
            if (sub.Product?.Handle == plan.Handle) return await ToDto(sub, ct);
            try
            {
                await Run<SubscriptionResponse, UpdateSubscriptionError>(ct, t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, cancellationToken: t), e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : RawReason(e));
            }
            catch (BillingException ex) when (Retryable(ex))
            {
                var again = await ReadSub(id, ct);
                if (again.Product?.Handle != plan.Handle) throw;
            }
            var after = await ReadSub(id, ct);
            if (after.Product?.Handle != plan.Handle)
                throw new BillingException(409, "The plan change was accepted but has not taken effect yet.");
            return await ToDto(after, ct);
        }
        finally
        {
            turn.Release();
        }
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDayResponse> GetUsage(string caller, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
        await ReadOwned(caller, id, ct);

        var comps = await Run<IReadOnlyList<SubscriptionComponentResponse>>(ct, t => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
        var entries = new List<UsageEntryDto>();
        var truncated = false;
        const int maxPages = 25;
        foreach (var c in comps.Select(x => x.Component))
        {
            if (c?.ComponentId == null || c.Kind != ComponentKind.MeteredComponent) continue;
            var componentId = c.ComponentId.Value;
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);
            for (var page = 1; ; page++)
            {
                var items = await Run<IReadOnlyList<MaxioAdvancedBilling.Models.UsageResponse>>(ct, t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: t));
                foreach (var u in items.Select(i => i.Usage))
                {
                    if (u.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                    var q = u.Quantity?.Match<string?>(s => s, n => n.ToString(CultureInfo.InvariantCulture), _ => null);
                    entries.Add(new UsageEntryDto(componentId, c.Name, c.UnitName, q, u.Memo, at));
                }
                if (items.Count < PER_PAGE) break;
                if (page >= maxPages) { truncated = true; break; }
            }
        }
        return new UsageDayResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entries, truncated);
    }

    // ---------------------------------------------------------------- staff

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        var slug = Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        return slug.Length == 0 ? "plan" : slug;
    }

    public async Task<PlanDto> CreatePlan(string name, decimal monthlyPrice, int brandId, string brandName, CancellationToken ct)
    {
        var cents = monthlyPrice * 100m;
        if (monthlyPrice <= 0 || cents != decimal.Truncate(cents))
            throw new BillingException(422, "monthlyPrice must be positive with at most two decimals.");
        var priceInCents = (long)cents;
        var familyHandle = $"eshop-brand-{brandId}";
        var handle = $"{Slug(brandName)}-{Slug(name)}";

        await Once("family:" + familyHandle, async t =>
        {
            var fams = await Run<IReadOnlyList<ProductFamilyResponse>>(t, tt => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: tt));
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle);
        }, async t =>
        {
            var r = await Run<ProductFamilyResponse, CreateProductFamilyError>(t, tt => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = familyHandle } }
            }, cancellationToken: tt), e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : RawReason(e));
            return r.ProductFamily ?? throw new BillingException(502, "The billing system returned no product family.");
        }, ct);

        var product = await Once("product:" + handle, async t =>
        {
            try
            {
                var r = await Run<ProductResponse>(t, tt => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: tt));
                return r.Product;
            }
            catch (BillingException ex) when (ex.Status == 404)
            {
                return null;
            }
        }, async t =>
        {
            var r = await Run<ProductResponse, CreateProductError>(t, tt => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = "handle:" + familyHandle,
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Description = name,
                        PriceInCents = priceInCents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false,
                    }
                }
            }, cancellationToken: tt), e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : RawReason(e));
            return r.Product ?? throw new BillingException(502, "The billing system returned no product.");
        }, ct);

        if (product.PriceInCents != priceInCents)
            throw new BillingException(409, $"A plan '{handle}' already exists with a different price.");
        return ToPlan(product);
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string currency, decimal price, CancellationToken ct)
    {
        currency = currency.Trim().ToUpperInvariant();
        var product = (await Run<ProductResponse>(ct, t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t))).Product
            ?? throw new BillingException(404, "Not found.");
        if (product.ArchivedAt != null) throw new BillingException(409, "The plan is archived.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");

        var site = (await Run<SiteResponse>(ct, t => _client.Sites.ReadSite(cancellationToken: t))).Site;
        if (site?.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"Currency '{currency}' is not enabled for pricing on the billing site.");

        var turn = _turns.GetOrAdd($"currency:{planId}:{currency}", _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            async Task<CurrencyPrice?> Existing()
            {
                var pp = (await Run<ProductPricePointResponse>(ct, t => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true
                }, cancellationToken: t))).PricePoint;
                return pp?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            }

            var cur = await Existing();
            if (cur == null)
            {
                try
                {
                    await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(ct, t => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = currency, Price = (int)decimal.Truncate(price), Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, cancellationToken: t), e => e.TryGetErrorArrayMapResponseModel(out var m) ? m.ToString() : RawReason(e));
                }
                catch (BillingException ex) when (Retryable(ex))
                {
                    if (await Existing() == null) throw;
                }
                cur = await Existing() ?? throw new BillingException(502, "The currency price was not found after creating it.");
            }
            if ((decimal?)cur.Price != price)
            {
                await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(ct, t => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = cur.Id ?? 0, Price = (double)price } }
                    }
                }, cancellationToken: t), e => e.TryGetErrorArrayMapResponseModel(out var m) ? m.ToString() : RawReason(e));
                cur = await Existing() ?? throw new BillingException(502, "The currency price was not found after updating it.");
                if ((decimal?)cur.Price != price)
                    throw new BillingException(502, $"The billing system holds {cur.Price} instead of {price} for {currency}.");
            }
            return new CurrencyPriceDto(planId, currency, (decimal)(cur.Price ?? 0));
        }
        finally
        {
            turn.Release();
        }
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
        var sub = await ReadSub(id, ct);
        var billing = new[] { SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure, SubscriptionState.Unpaid, SubscriptionState.TrialEnded };
        if (sub.State == null || !billing.Contains(sub.State))
            throw new BillingException(409, $"A subscription that is {sub.State} is not billed, so it has no next billing date to set.");

        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today)
            throw new BillingException(422, "The next billing date must be in the future.");
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        static bool Matches(Subscription s, DateOnly d) =>
            (s.NextAssessmentAt is { } a && DateOnly.FromDateTime(a.DateTime) == d) || (s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == d);

        if (Matches(sub, day)) return await ToDto(sub, ct);
        try
        {
            await Run<SubscriptionResponse, UpdateSubscriptionError>(ct, t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: t), e => e.TryGetErrorListResponseModel(out var m) ? ListReason(m) : RawReason(e));
        }
        catch (BillingException ex) when (Retryable(ex))
        {
            if (!Matches(await ReadSub(id, ct), day)) throw;
        }
        var after = await ReadSub(id, ct);
        if (!Matches(after, day))
            throw new BillingException(502, $"The billing system did not apply the date (next billing is {after.NextAssessmentAt:O}).");
        return await ToDto(after, ct);
    }
}
