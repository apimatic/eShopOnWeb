using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All calls to Maxio (billing system of record). The provider judges state and eligibility;
/// the app refuses only on who the caller is / what they own, request shape, and the offered-set invariants.
/// </summary>
public class MaxioBillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, BillingClaimStore claims,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    private async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    private static BillingException FromStatus(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Billing system answered {code}." : detail!;
        if (code is 401 or 403) return new BillingException(502, "Billing system unavailable.", inner);
        if (code == 429) return new BillingException(503, "Billing system is busy; try again shortly.", inner);
        if (code is >= 400 and < 500) return new BillingException(code, reason, inner);
        return new BillingException(502, "Billing system error.", inner);
    }

    private static string? Raw(RawError e)
    {
        try
        {
            var s = e.ReadAsString();
            return s?.Length > 300 ? s[..300] : s;
        }
        catch (Exception) { return null; }
    }

    private static string? ErrList(ErrorListResponse1 e) => string.Join("; ", e.Errors);

    /// <summary>Runs an SDK call, translating every SDK failure into a BillingException. Errors come as (status, detail).</summary>
    private async Task<T> Call<T>(string op, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            Log(op, ex);
            throw FromStatus(ex.StatusCode, Raw(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            Log(op, ex);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            throw FromStatus(ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            // typed error bodies: the status carries the meaning; the typed catches in CallTyped add the detail
            Log(op, ex);
            throw FromStatus(ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio {Op} timed out", op);
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio {Op} connection failure", op);
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Op} credentials missing or rejected", op);
            throw new BillingException(502, "Billing system unavailable.", ex);
        }
    }

    /// <summary>Case A operation: reads the typed error body for its reason.</summary>
    private Task<T> Call<T, TError>(string op, Func<Task<T>> call, Func<TError, string?> describe) where TError : ApiError
    {
        return Call(op, async () =>
        {
            try
            {
                return await call();
            }
            catch (ApiException<TError> ex)
            {
                string? detail = null;
                try { detail = describe(ex.Error); } catch (Exception) { /* keep status only */ }
                if (detail == null && ex.Error.TryGetRawError(out var raw)) detail = Raw(raw);
                Log(op, ex);
                throw FromStatus(ex.StatusCode, detail, ex);
            }
        });
    }

    private void Log(string op, ApiException ex)
    {
        _logger.LogWarning("Maxio {Op} answered {Status}; headers: {Headers}", op, (int)ex.StatusCode,
            string.Join(",", ex.Headers.Select(h => h.Key).Where(k => k.Contains("request", StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>
    /// A write: no SDK retries; when the connection fails after Maxio may have acted, settle by re-reading.
    /// </summary>
    private async Task<T> Write<T>(string op, Func<RequestOptions, Task<T>> send, Func<Task<T?>> settle) where T : class
    {
        try
        {
            return await send(NoRetry);
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            T? found = null;
            try { found = await settle(); }
            catch (Exception) { /* outcome stays unknown */ }
            if (found != null) return found;
            throw new BillingException(504, "The outcome of the request is unknown; check the subscription before retrying.", ex);
        }
    }

    private async Task<T> Claimed<T>(string key, CancellationToken ct, Func<Task<T>> body)
    {
        await _claims.ClaimAsync(key, ct);
        try
        {
            return await body();
        }
        finally
        {
            await _claims.ReleaseAsync(key, CancellationToken.None);
        }
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle, p.Name, p.PriceInCents, p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null,
        p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.CurrentPeriodEndsAt, s.NextAssessmentAt,
        s.BalanceInCents, s.BalanceInCents.HasValue ? s.BalanceInCents.Value <= 0 : null);

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Products, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await Call("ListProducts", () => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product));
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private async Task<Product> RequireOffered(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await OfferedPlans(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match != null) return match;
        if (truncated) throw new BillingException(503, "The plan list is incomplete; try again later.");
        throw new BillingException(400, $"'{handle}' is not an offered plan.");
    }

    public Task<ListPlansResponse> ListPlans(CancellationToken ct) => Bounded(ct, async t =>
    {
        var (products, truncated) = await OfferedPlans(t);
        return new ListPlansResponse(products.Select(ToPlan).ToList(), truncated);
    });

    // ---------------------------------------------------------------- subscriptions

    private async Task<Subscription> Owned(string caller, int id, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await Call("ReadSubscription", () => _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (sub == null || !string.Equals(sub.Customer?.Reference, caller, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<int> ResolveCustomer(string caller, CancellationToken ct)
    {
        try
        {
            var found = await Call("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: ct));
            if (found.Customer.Id.HasValue) return found.Customer.Id.Value;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { /* not yet a customer */ }

        var user = await _users.FindByNameAsync(caller);
        if (user == null) throw new BillingException(401, "Unknown user.");
        if (string.IsNullOrWhiteSpace(user.Email)) throw new BillingException(400, "Your account has no email address, which billing needs.");

        return await Claimed($"customer:{caller}", ct, async () =>
        {
            var created = await Write("CreateCustomer", opts => Call<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
                    "CreateCustomer",
                    () => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = caller,
                                LastName = caller,
                                Email = user.Email!,
                                Reference = caller,
                            }
                        }
                    }, opts, ct),
                    e => null),
                async () => await _client.Customers.ReadCustomerByReference(
                    new Req.Customers.ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: ct));
            return created.Customer.Id ?? throw new BillingException(502, "Billing system returned no customer id.");
        });
    }

    public Task<SubscriptionDto> Subscribe(string caller, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var handle = planHandle.Trim();
        return await Claimed($"subscribe:{caller}:{handle}", t, async () =>
        {
            await RequireOffered(handle, t);
            var customerId = await ResolveCustomer(caller, t);
            var site = (await Call("ReadSite", () => _client.Sites.ReadSite(cancellationToken: t))).Site;
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = Guid.NewGuid().ToString("N");
            var result = await Write("CreateSubscription", opts => Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
                    "CreateSubscription",
                    () => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            }
                        }
                    }, opts, t),
                    e => e.TryGetErrorListResponse1(out var l) ? ErrList(l) : null),
                async () =>
                {
                    var found = await _client.Subscriptions.FindSubscription(
                        new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: t);
                    return found;
                });
            return ToDto(result.Subscription ?? throw new BillingException(502, "Billing system returned no subscription."));
        });
    });

    public Task<SubscriptionDto> GetSubscription(string caller, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var dto = ToDto(await Owned(caller, id, t));
        if (dto.Paid == null) throw new BillingException(502, "The billing system did not report a balance for this subscription.");
        return dto;
    });

    private async Task<SubscriptionDto> StateWrite(string caller, int id, string op, CancellationToken ct,
        Func<RequestOptions, CancellationToken, Task<SubscriptionResponse>> send, Func<Subscription, bool> settled)
    {
        await Owned(caller, id, ct);
        var result = await Write(op, opts => send(opts, ct), async () =>
        {
            var again = (await _client.Subscriptions.ReadSubscription(
                new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
            return again != null && settled(again) ? new SubscriptionResponse { Subscription = again } : null;
        });
        return ToDto(result.Subscription ?? throw new BillingException(502, "Billing system returned no subscription."));
    }

    private static string? Errs(ErrorListResponse1? l) => l == null ? null : ErrList(l);

    public Task<SubscriptionDto> Pause(string caller, int id, CancellationToken ct) => Bounded(ct, t =>
        StateWrite(caller, id, "PauseSubscription", t,
            (opts, c) => Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>("PauseSubscription",
                () => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, opts, c),
                e => e.TryGetErrorListResponse1(out var l) ? ErrList(l) : null),
            s => s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Paused));

    public Task<SubscriptionDto> Resume(string caller, int id, CancellationToken ct) => Bounded(ct, t =>
        StateWrite(caller, id, "ResumeSubscription", t,
            (opts, c) => Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>("ResumeSubscription",
                () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, opts, c),
                e => e.TryGetErrorListResponse1(out var l) ? ErrList(l) : null),
            s => s.State != SubscriptionState.OnHold && s.State != SubscriptionState.Paused));

    public Task<SubscriptionDto> Cancel(string caller, int id, CancellationToken ct) => Bounded(ct, t =>
        StateWrite(caller, id, "CancelSubscription", t,
            (opts, c) => Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>("CancelSubscription",
                () => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, opts, c),
                e => null),
            s => s.State == SubscriptionState.Canceled));

    public Task<SubscriptionDto> Restart(string caller, int id, CancellationToken ct) => Bounded(ct, t =>
        StateWrite(caller, id, "ReactivateSubscription", t,
            (opts, c) => Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>("ReactivateSubscription",
                () => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, opts, c),
                e => e.TryGetErrorListResponse1(out var l) ? ErrList(l) : null),
            s => s.State != SubscriptionState.Canceled));

    public Task<SubscriptionDto> Switch(string caller, int id, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await Owned(caller, id, t);
        var plan = await RequireOffered(planHandle, t);
        var handle = plan.Handle!;
        Func<Subscription, bool> done = s => string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);

        if (sub.State == SubscriptionState.Canceled)
        {
            // migration only accepts active/trialing subscriptions; an update moves a canceled one to the new plan
            var r = await Write("UpdateSubscription", opts => Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                    "UpdateSubscription",
                    () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                    }, opts, t),
                    e => e.TryGetErrorListResponse1(out var l) ? ErrList(l) : null),
                () => ReadIf(id, done, t));
            return ToDto(r.Subscription ?? throw new BillingException(502, "Billing system returned no subscription."));
        }

        var m = await Write("MigrateSubscriptionProduct", opts => Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                "MigrateSubscriptionProduct",
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } }
                }, opts, t),
                e => e.TryGetErrorListResponse1(out var l) ? ErrList(l) : null),
            () => ReadIf(id, done, t));
        return ToDto(m.Subscription ?? throw new BillingException(502, "Billing system returned no subscription."));
    });

    private async Task<SubscriptionResponse?> ReadIf(int id, Func<Subscription, bool> predicate, CancellationToken ct)
    {
        var again = (await _client.Subscriptions.ReadSubscription(
            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        return again != null && predicate(again) ? new SubscriptionResponse { Subscription = again } : null;
    }

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> Usage(string caller, int id, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required as YYYY-MM-DD.");
        await Owned(caller, id, t);

        var components = await Call("ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));

        var since = new DateTimeOffset(day.Date, TimeSpan.Zero);
        var until = since.AddDays(1); // until_date is midnight of the date given
        var anyTruncated = false;
        var result = new List<ComponentUsageDto>();

        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
        {
            var rows = new List<Usage>();
            var truncated = false;
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await Call("ListUsages", () => _client.SubscriptionComponents.ListUsages(
                    new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: t));
                rows.AddRange(batch.Select(b => b.Usage));
                if (batch.Count < PerPage) break;
                if (page == MaxPages) truncated = true;
            }

            // until_date is inclusive of its midnight: keep only usage recorded on the requested calendar day
            var entries = rows.Where(u => u.CreatedAt.HasValue && u.CreatedAt.Value.Date == day.Date)
                .Select(u => new UsageEntryDto(u.Id, QuantityOf(u), u.Memo, u.CreatedAt)).ToList();
            anyTruncated |= truncated;
            result.Add(new ComponentUsageDto(c!.ComponentId, c.ComponentHandle, c.Name, c.UnitName, entries, entries.Sum(e => e.Quantity), truncated));
        }

        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    });

    private static decimal QuantityOf(Usage u)
    {
        var q = u.Quantity;
        if (q == null) return 0m;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        if (q.TryGetInt(out var i)) return i;
        return 0m;
    }

    // ---------------------------------------------------------------- staff

    public Task<PlanDto> CreatePlan(string? name, decimal? price, string? brand, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price == null || price <= 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new BillingException(400, "monthlyPrice must be positive with at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

        var brands = await _brands.ListAsync(t);
        var catalogBrand = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? (int.TryParse(brand.Trim(), out var bid) ? brands.FirstOrDefault(b => b.Id == bid) : null);
        if (catalogBrand == null) throw new BillingException(400, "brand is not in the catalog.");

        var brandSlug = Slug(catalogBrand.Brand);
        var familyHandle = $"eshop-brand-{brandSlug}";
        var family = await FindFamily(catalogBrand.Brand, familyHandle, t);
        if (family == null)
        {
            family = await Claimed($"family:{brandSlug}", t, async () =>
            {
                var r = await Write("CreateProductFamily", opts => Call<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                        "CreateProductFamily",
                        () => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest
                            {
                                ProductFamily = new CreateProductFamily { Name = catalogBrand.Brand, Handle = familyHandle }
                            }
                        }, opts, t),
                        e => e.TryGetErrorListResponse1(out var l) ? ErrList(l) : null),
                    async () =>
                    {
                        var f = await FindFamily(catalogBrand.Brand, familyHandle, t);
                        return f == null ? null : new ProductFamilyResponse { ProductFamily = f };
                    });
                return r.ProductFamily ?? throw new BillingException(502, "Billing system returned no product family.");
            });
        }

        var productHandle = $"{brandSlug}-{Slug(name)}";
        return await Claimed($"plan:{productHandle}", t, async () =>
        {
            var r = await Write("CreateProduct", opts => Call<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
                    "CreateProduct",
                    () => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                    {
                        ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Handle = productHandle,
                                Description = name.Trim(),
                                PriceInCents = (long)decimal.Round(price.Value * 100m),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            }
                        }
                    }, opts, t),
                    e => e.TryGetErrorListResponse1(out var l) ? ErrList(l) : null),
                async () => await _client.Products.ReadProductByHandle(
                    new Req.Products.ReadProductByHandleRequest { ApiHandle = productHandle }, cancellationToken: t));
            return ToPlan(r.Product);
        });
    });

    private async Task<ProductFamily?> FindFamily(string name, string handle, CancellationToken ct)
    {
        var families = await Call("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(
            new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f?.Id != null &&
                (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(f.Handle, handle, StringComparison.Ordinal)));
    }

    public Task<PlanCurrencyPricesResponse> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price == null || price <= 0) throw new BillingException(400, "price must be positive.");
        if (decimal.Truncate(price.Value) != price.Value)
            throw new BillingException(400, "price must be a whole number of currency units.");

        var (products, truncated) = await OfferedPlans(t);
        if (products.All(p => p.Id != planId))
        {
            if (truncated) throw new BillingException(503, "The plan list is incomplete; try again later.");
            throw new BillingException(404, "Plan not found.");
        }

        var product = (await Call("ReadProduct", () => _client.Products.ReadProduct(
            new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t))).Product;
        var pricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId
            ?? throw new BillingException(502, "The plan has no price point to price in another currency.");
        var code = currency.Trim().ToUpperInvariant();

        return await Claimed($"currency:{planId}:{code}", t, async () =>
        {
            var r = await Write("CreateProductCurrencyPrices", opts => Call<MaxioAdvancedBilling.Models.CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                    "CreateProductCurrencyPrices",
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, opts, t),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? m.Errors == null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}").Distinct()) : null),
                async () =>
                {
                    var pp = await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true,
                    }, cancellationToken: t);
                    var prices = pp.PricePoint.CurrencyPrices?.Where(c => c.Currency == code).ToList();
                    return prices is { Count: > 0 } ? new MaxioAdvancedBilling.Models.CurrencyPricesResponse { CurrencyPrices = prices } : null;
                });
            return new PlanCurrencyPricesResponse(planId,
                r.CurrencyPrices.Select(c => new CurrencyPriceDto(c.Currency, c.Price, c.FormattedPrice, c.Role?.Value)).ToList());
        });
    });

    public Task<NextBillingDateResponse> SetNextBillingDate(int id, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required as YYYY-MM-DD.");
        var at = new DateTimeOffset(day.Date.AddHours(12), TimeSpan.Zero);

        var r = await Write("UpdateSubscription", opts => Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                "UpdateSubscription",
                () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, opts, t),
                e => e.TryGetErrorListResponse1(out var l) ? ErrList(l) : null),
            () => ReadIf(id, s => s.CurrentPeriodEndsAt?.Date == day.Date, t));
        var ends = r.Subscription?.CurrentPeriodEndsAt;
        return new NextBillingDateResponse(id, (ends?.Date ?? day.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    });
}
