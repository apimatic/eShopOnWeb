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
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit, string? Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int? Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long? BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt, DateTimeOffset? OnHoldAt, DateTimeOffset? AutomaticallyResumeAt);
public record UsageEntryDto(long? Id, string? Memo, string? Quantity, DateTimeOffset? CreatedAt);
public record ComponentUsageDto(int? ComponentId, string? ComponentHandle, string? Name, string? UnitName, IReadOnlyList<UsageEntryDto> Usages, decimal? Total, bool Truncated);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDateDto(int SubscriptionId, DateTimeOffset RequestedNextBillingAt, DateTimeOffset? CurrentPeriodEndsAt);

/// <summary>
/// All Maxio calls of the billing endpoints. Maxio is the system of record; the app refuses only malformed requests and
/// subscriptions the caller does not own, and turns the provider's refusals into the caller's 4xx.
/// </summary>
public class MaxioBilling
{
    private const int MaxPages = 25;
    private const int PageSize = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static CollectionMethod? s_collectionMethod;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- shared plumbing

    public static string ReferenceFor(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            throw new MaxioException(401, "The token carries no user name.");
        return userName.Trim().ToLowerInvariant();
    }

    /// <summary>Bounds the whole handler (several SDK calls) by one budget linked to the request's own cancellation.</summary>
    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new MaxioException(504, "Billing did not finish in time; the outcome may be unknown, read the resource to check.");
        }
    }

    private static MaxioException Map(HttpStatusCode status, string? reason, Exception inner)
    {
        var code = (int)status;
        var text = string.IsNullOrWhiteSpace(reason) ? $"Maxio answered {code}." : reason!;
        return code switch
        {
            401 or 403 => new MaxioException(502, "The billing provider rejected the application's credentials.", inner),
            429 => new MaxioException(503, "The billing provider is busy; try again shortly.", inner),
            >= 400 and < 500 => new MaxioException(code, text, inner),
            _ => new MaxioException(502, "The billing provider failed to answer.", inner),
        };
    }

    private static string? Reasons(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return null; }
    }

    private static string? ListReasons(ErrorListResponse1 l) => string.Join("; ", l.Errors);

    private static string Json(object body) => System.Text.Json.JsonSerializer.Serialize(body, body.GetType());

    private static string? RawDetail(RawError r) => Reasons(r);

    /// <summary>
    /// One call through the shared ladder. <paramref name="detail"/> reads the typed error body of this operation;
    /// <paramref name="settle"/> (writes only) re-reads provider state after a transport failure.
    /// </summary>
    private async Task<T> Call<T, TError>(Func<Task<T>> call, Func<TError, string?> detail, Func<Task<T?>>? settle = null) where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            throw Map(ex.StatusCode, detail(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new MaxioException(502, "The billing provider answered with a response that could not be read.", ex);
            throw Map(ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw Map(ex.StatusCode, null, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogWarning(ex, "Maxio connection failure");
            if (settle != null)
            {
                T? settled = null;
                try { settled = await settle(); }
                catch (Exception) { /* the re-read failed too: outcome unknown */ }
                if (settled != null) return settled;
            }
            throw new MaxioException(504, settle == null
                ? "The billing provider did not answer."
                : "The billing provider did not answer; the outcome is unknown, read the resource to see whether it applied.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new MaxioException(502, "The billing provider credentials are missing or unusable.", ex);
        }
    }

    private async Task<T> Claimed<T>(string key, Func<Task<T>> work)
    {
        _db.MaxioWriteClaims.Add(new MaxioWriteClaim(key));
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            throw new MaxioException(409, "The same request is already in progress.");
        }
        try
        {
            return await work();
        }
        finally
        {
            _db.ChangeTracker.Clear();
            try
            {
                var claim = new MaxioWriteClaim(key);
                _db.Attach(claim);
                _db.Remove(claim);
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException ex)
            {
                _logger.LogError(ex, "Could not release billing claim {ClaimKey}", key);
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

    private async Task<SubscriptionResponse?> TryReadSubscription(int id, CancellationToken ct)
    {
        try { return await _client.Subscriptions.ReadSubscription(new() { SubscriptionId = id }, cancellationToken: ct); }
        catch (ApiException) { return null; }
    }

    /// <summary>Reads the subscription and answers 404 unless it belongs to the caller (the customer's reference).</summary>
    private async Task<MaxioAdvancedBilling.Models.Subscription> Owned(string reference, int id, CancellationToken ct)
    {
        SubscriptionResponse response;
        try
        {
            response = await Call<SubscriptionResponse, RawError>(
                () => _client.Subscriptions.ReadSubscription(new() { SubscriptionId = id }, cancellationToken: ct), RawDetail);
        }
        catch (MaxioException e) when (e.StatusCode == 404)
        {
            throw new MaxioException(404, "Subscription not found.");
        }
        var sub = response.Subscription ?? throw new MaxioException(502, "The billing provider returned no subscription.");
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
            throw new MaxioException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription s)
    {
        if (s.BalanceInCents is null)
            throw new MaxioException(502, "The billing provider did not report the subscription balance.");
        return new SubscriptionDto(s.Id, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.BalanceInCents <= 0, s.BalanceInCents,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt, s.OnHoldAt, s.AutomaticallyResumeAt);
    }

    private static SubscriptionDto ToDto(SubscriptionResponse r) =>
        ToDto(r.Subscription ?? throw new MaxioException(502, "The billing provider returned no subscription."));

    private static PlanDto ToDto(Product p) => new(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    // ---------------------------------------------------------------- 1 plans

    public Task<PlanListDto> ListPlans(CancellationToken requestAborted) => Bounded(async ct =>
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await Call<IReadOnlyList<ProductResponse>, RawError>(
                () => _client.Products.ListProducts(new() { Page = page, PerPage = PageSize }, cancellationToken: ct), RawDetail);
            plans.AddRange(items.Select(i => ToDto(i.Product)));
            if (items.Count < PageSize) break;
            if (page == MaxPages) truncated = true;
        }
        return new PlanListDto(plans, truncated);
    }, requestAborted);

    // ---------------------------------------------------------------- 2 subscribe

    public Task<SubscriptionDto> Subscribe(string? userName, string? planHandle, CancellationToken requestAborted)
    {
        var reference = ReferenceFor(userName);
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new MaxioException(400, "planHandle is required.");
        return Bounded(ct => Claimed($"subscribe:{reference}:{planHandle}", async () =>
        {
            var customerId = await FindOrCreateCustomer(userName!, reference, ct);
            var method = await CollectionMethodForSite(ct);
            var token = Guid.NewGuid().ToString("N");
            var created = await Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new()
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = planHandle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = token,
                        },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListReasons(l) : e.TryGetRawError(out var r) ? Reasons(r) : null,
                settle: async () =>
                {
                    try { return await _client.Subscriptions.FindSubscription(new() { Reference = token }, cancellationToken: ct); }
                    catch (ApiException) { return null; }
                });
            return ToDto(created);
        }), requestAborted);
    }

    private async Task<int> FindOrCreateCustomer(string userName, string reference, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            try
            {
                var found = await Call<CustomerResponse, RawError>(
                    () => _client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct), RawDetail);
                return found.Customer.Id;
            }
            catch (MaxioException e) when (e.StatusCode == 404) { return null; }
        }

        var existing = await Find();
        if (existing != null) return existing.Value;

        var user = await _users.FindByNameAsync(userName.Trim());
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : userName.Contains('@') ? userName.Trim() : null;
        if (email == null)
            throw new MaxioException(400, "The account has no email address, so it cannot be a billing customer.");
        var local = email.Split('@')[0];

        return await Claimed($"customer:{reference}", async () =>
        {
            var again = await Find();
            if (again != null) return again.Value;
            var created = await Call<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new()
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(local) ? userName.Trim() : local,
                            LastName = userName.Trim(),
                            Email = email,
                            Reference = reference,
                        },
                    },
                }, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponse1(out var c) ? Json(c) : e.TryGetRawError(out var r) ? Reasons(r) : null,
                settle: async () =>
                {
                    try { return await _client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct); }
                    catch (ApiException) { return null; }
                });
            return created.Customer.Id ?? throw new MaxioException(502, "The billing provider returned no customer id.");
        });
    }

    private async Task<CollectionMethod> CollectionMethodForSite(CancellationToken ct)
    {
        if (s_collectionMethod != null) return s_collectionMethod;
        var site = await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct), RawDetail);
        s_collectionMethod = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        return s_collectionMethod;
    }

    // ---------------------------------------------------------------- 3 page, 4/5 transitions, 6 switch

    public Task<SubscriptionDto> GetSubscription(string? userName, int id, CancellationToken requestAborted) =>
        Bounded(async ct => ToDto(await Owned(ReferenceFor(userName), id, ct)), requestAborted);

    private Task<SubscriptionDto> Transition<TError>(string? userName, int id, Func<CancellationToken, Task<SubscriptionResponse>> call,
        Func<TError, string?> detail, Func<MaxioAdvancedBilling.Models.Subscription, bool> applied, CancellationToken requestAborted) =>
        Bounded(async ct =>
        {
            await Owned(ReferenceFor(userName), id, ct);
            var response = await Call<SubscriptionResponse, TError>(() => call(ct), detail, settle: async () =>
            {
                var re = await TryReadSubscription(id, ct);
                return re?.Subscription != null && applied(re.Subscription) ? re : null;
            });
            return ToDto(response);
        }, requestAborted);

    public Task<SubscriptionDto> Pause(string? userName, int id, CancellationToken ct) =>
        Transition<MaxioAdvancedBilling.Errors.PauseSubscriptionError>(userName, id,
            c => _client.SubscriptionStatus.PauseSubscription(new() { SubscriptionId = id }, cancellationToken: c),
            e => e.TryGetErrorListResponse1(out var l) ? ListReasons(l) : e.TryGetRawError(out var r) ? Reasons(r) : null,
            s => s.State == SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> Resume(string? userName, int id, CancellationToken ct) =>
        Transition<MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(userName, id,
            c => _client.SubscriptionStatus.ResumeSubscription(new() { SubscriptionId = id }, cancellationToken: c),
            e => e.TryGetErrorListResponse1(out var l) ? ListReasons(l) : e.TryGetRawError(out var r) ? Reasons(r) : null,
            s => s.State != SubscriptionState.OnHold, ct);

    public Task<SubscriptionDto> Cancel(string? userName, int id, CancellationToken ct) =>
        Transition<MaxioAdvancedBilling.Errors.CancelSubscriptionError>(userName, id,
            c => _client.SubscriptionStatus.CancelSubscription(new() { SubscriptionId = id }, cancellationToken: c),
            e => e.TryGetCancelSubscriptionErrorResponse(out var m) ? Json(m) : e.TryGetRawError(out var r) ? Reasons(r) : null,
            s => s.State == SubscriptionState.Canceled, ct);

    public Task<SubscriptionDto> Restart(string? userName, int id, CancellationToken ct) =>
        Transition<MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(userName, id,
            c => _client.SubscriptionStatus.ReactivateSubscription(new()
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true },
            }, cancellationToken: c),
            e => e.TryGetErrorListResponse1(out var l) ? ListReasons(l) : e.TryGetRawError(out var r) ? Reasons(r) : null,
            s => s.State != SubscriptionState.Canceled, ct);

    public Task<SubscriptionDto> Switch(string? userName, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new MaxioException(400, "planHandle is required.");
        return Transition<MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(userName, id,
            c => _client.Subscriptions.UpdateSubscription(new()
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } },
            }, cancellationToken: c),
            e => e.TryGetErrorListResponse1(out var l) ? ListReasons(l) : e.TryGetRawError(out var r) ? Reasons(r) : null,
            s => string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal), ct);
    }

    // ---------------------------------------------------------------- 7 usage

    public Task<UsageDto> Usage(string? userName, int id, string? date, CancellationToken requestAborted)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioException(400, "date must be given as YYYY-MM-DD.");
        // Maxio stamps usage in the site time zone; fetch a window wide enough for any offset and keep the entries whose own date is the one asked for.
        var since = new DateTimeOffset(DateTime.SpecifyKind(day, DateTimeKind.Utc)).AddDays(-1);
        var until = since.AddDays(3);
        return Bounded(async ct =>
        {
            await Owned(ReferenceFor(userName), id, ct);
            var components = await Call<IReadOnlyList<SubscriptionComponentResponse>, RawError>(
                () => _client.SubscriptionComponents.ListSubscriptionComponents(new() { SubscriptionId = id }, cancellationToken: ct), RawDetail);
            var result = new List<ComponentUsageDto>();
            foreach (var comp in components.Select(c => c.Component).Where(c => c?.Kind == ComponentKind.MeteredComponent && c.ComponentId != null))
            {
                var entries = new List<UsageEntryDto>();
                var truncated = false;
                decimal total = 0;
                var numeric = true;
                for (var page = 1; page <= MaxPages; page++)
                {
                    var usages = await Call<IReadOnlyList<UsageResponse>, RawError>(() => _client.SubscriptionComponents.ListUsages(new()
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(comp!.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct), RawDetail);
                    foreach (var u in usages)
                    {
                        if (u.Usage.CreatedAt is not { } stamped || stamped.Date != day.Date) continue;
                        string? q = null;
                        if (u.Usage.Quantity is { } qv)
                        {
                            if (qv.TryGetInt(out var qi)) { q = qi.ToString(CultureInfo.InvariantCulture); total += qi; }
                            else if (qv.TryGetString(out var qs)) { q = qs; if (decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) total += d; else numeric = false; }
                            else numeric = false;
                        }
                        entries.Add(new UsageEntryDto(u.Usage.Id, u.Usage.Memo, q, u.Usage.CreatedAt));
                    }
                    if (usages.Count < PageSize) break;
                    if (page == MaxPages) truncated = true;
                }
                result.Add(new ComponentUsageDto(comp!.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName, entries, numeric ? total : null, truncated));
            }
            return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
        }, requestAborted);
    }

    // ---------------------------------------------------------------- 8 new plan

    public static string Slug(string? s)
    {
        var sb = new StringBuilder();
        foreach (var ch in (s ?? "").Trim().ToLowerInvariant())
            sb.Append(ch is >= 'a' and <= 'z' or >= '0' and <= '9' ? ch : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    private static long? ToCents(decimal? price)
    {
        if (price is null or <= 0 || decimal.Round(price.Value, 2) != price.Value) return null;
        return (long)(price.Value * 100m);
    }

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(brand)) throw new MaxioException(400, "brand is required.");
        var cents = ToCents(monthlyPrice) ?? throw new MaxioException(400, "monthlyPrice must be a positive amount with at most 2 decimals.");
        var brandSlug = Slug(brand);
        var handle = $"{brandSlug}-{Slug(name)}";
        if (brandSlug.Length == 0 || Slug(name).Length == 0) throw new MaxioException(400, "name and brand must contain letters or digits.");

        return Bounded(async ct =>
        {
            var catalogBrands = await _brands.ListAsync(ct);
            var match = catalogBrands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null)
                throw new MaxioException(422, $"Unknown brand '{brand}'. Brands in the catalog: {string.Join(", ", catalogBrands.Select(b => b.Brand))}.");

            var familyHandle = await FamilyHandleFor(match.Brand, Slug(match.Brand), ct);
            return await Claimed($"plan:{handle}", async () =>
            {
                var created = await Call<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
                    () => _client.Products.CreateProduct(new()
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Handle = handle,
                                Description = name.Trim(),
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                            },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? ListReasons(l) : e.TryGetRawError(out var r) ? Reasons(r) : null,
                    settle: async () =>
                    {
                        try { return await _client.Products.ReadProductByHandle(new() { ApiHandle = handle }, cancellationToken: ct); }
                        catch (ApiException) { return null; }
                    });
                return ToDto(created.Product);
            });
        }, requestAborted);
    }

    private async Task<string> FamilyHandleFor(string brandName, string brandSlug, CancellationToken ct)
    {
        async Task<string?> Find()
        {
            var families = await Call<IReadOnlyList<ProductFamilyResponse>, RawError>(
                () => _client.ProductFamilies.ListProductFamilies(new(), cancellationToken: ct), RawDetail);
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.ArchivedAt == null
                    && (string.Equals(f.Handle, brandSlug, StringComparison.OrdinalIgnoreCase) || string.Equals(f.Name, brandName, StringComparison.OrdinalIgnoreCase)))?.Handle;
        }

        var found = await Find();
        if (found != null) return found;
        return await Claimed($"family:{brandSlug}", async () =>
        {
            var again = await Find();
            if (again != null) return again;
            var created = await Call<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new()
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = brandSlug } },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListReasons(l) : e.TryGetRawError(out var r) ? Reasons(r) : null,
                settle: async () =>
                {
                    var h = await Find();
                    return h == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Handle = h } };
                });
            return created.ProductFamily?.Handle ?? brandSlug;
        });
    }

    // ---------------------------------------------------------------- 9 currency price

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new MaxioException(400, "currency must be a 3-letter code.");
        // Maxio's request takes an int and reports currency prices as decimal major units (CurrencyPrice.Price is a double
        // beside formatted_price), so only a whole number of major units can be sent.
        if (price is null or <= 0 || price != decimal.Truncate(price.Value) || price > int.MaxValue)
            throw new MaxioException(400, "price must be a positive whole number of currency units; Maxio does not accept fractions for currency prices.");
        var units = (int)price.Value;
        var code = currency.Trim().ToUpperInvariant();
        return Bounded(ct => Claimed($"currency:{planId}:{code}", async () =>
        {
            var product = await Call<ProductResponse, RawError>(() => _client.Products.ReadProduct(new() { ProductId = planId }, cancellationToken: ct), RawDetail);
            var pricePointId = product.Product.DefaultProductPricePointId
                ?? throw new MaxioException(422, "The plan has no default price point to price in another currency.");
            await Call<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new()
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = units, Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var m) ? Json(m) : e.TryGetRawError(out var r) ? Reasons(r) : null,
                settle: async () =>
                {
                    var pp = await _client.ProductPricePoints.ReadProductPricePoint(new()
                    {
                        ProductId = ProductIdModel.Int(planId),
                        PricePointId = PricePointIdModel.Int(pricePointId),
                        CurrencyPrices = true,
                    }, cancellationToken: ct);
                    return pp.PricePoint.CurrencyPrices?.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) == true
                        ? new CurrencyPricesResponse { CurrencyPrices = pp.PricePoint.CurrencyPrices! } : null;
                });
            return new CurrencyPriceDto(planId, code, price!.Value);
        }), requestAborted);
    }

    // ---------------------------------------------------------------- 10 next billing date

    public Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken requestAborted)
    {
        DateTimeOffset when;
        if (DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            when = new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc).AddHours(12));
        else if (!DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out when) || date!.Length < 20)
            throw new MaxioException(400, "date must be YYYY-MM-DD or a full ISO timestamp with offset.");
        return Bounded(async ct =>
        {
            var response = await Call<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new()
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListReasons(l) : e.TryGetRawError(out var r) ? Reasons(r) : null,
                settle: async () =>
                {
                    var re = await TryReadSubscription(id, ct);
                    return re?.Subscription?.CurrentPeriodEndsAt is { } e && Math.Abs((e - when).TotalMinutes) < 1 ? re : null;
                });
            return new NextBillingDateDto(id, when, response.Subscription?.CurrentPeriodEndsAt);
        }, requestAborted);
    }
}
