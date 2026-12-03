using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string Brand, int BrandId, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, long? BalanceInCents, bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt, bool? CancelAtEndOfPeriod, DateTimeOffset? CanceledAt);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Total, int Entries, bool Truncated);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>The provider refused (or could not answer) a call. ProviderStatus is the HTTP status Maxio sent, if any.</summary>
public class ProviderException : BillingException
{
    public int? ProviderStatus { get; }

    public ProviderException(int statusCode, int? providerStatus, string message, Exception? inner = null)
        : base(statusCode, message, inner)
    {
        ProviderStatus = providerStatus;
    }
}

/// <summary>A write whose connection failed: the provider may or may not have acted.</summary>
public class UnknownOutcomeException : ProviderException
{
    public UnknownOutcomeException(string message, Exception inner) : base(502, null, message, inner) { }
}

/// <summary>All Maxio calls of the PublicApi live here; endpoints stay thin.</summary>
public class BillingService
{
    public const string FamilyHandle = "eshoponweb-plans";
    private static readonly Regex HandlePattern = new(@"^b(\d+)-", RegexOptions.Compiled);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(5);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private const int MaxPlanPages = 20;
    private const int MaxUsagePages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, CatalogContext db,
        ILogger<BillingService> log)
    {
        _client = client;
        _brands = brands;
        _db = db;
        _log = log;
    }

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    // ------------------------------------------------------------------ error boundary

    private static string? Join(IReadOnlyList<string>? errors) =>
        errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    private static string? ListReason<TE>(ApiException ex, Func<TE, string?> read) where TE : ApiError =>
        ex is ApiException<TE> typed ? read(typed.Error) : null;

    private static string? Reason1(ErrorListResponse1? e) => Join(e?.Errors);

    private async Task<T> Call<T>(string what, Func<Task<T>> call, Func<ApiException, string?>? reason = null)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            var detail = reason?.Invoke(ex);
            if (detail is null && ex is ApiException<RawError> raw)
            {
                try
                {
                    var text = raw.Error.ReadAsString();
                    detail = text is { Length: > 0 } ? (text.Length > 300 ? text[..300] : text) : null;
                }
                catch (Exception) { /* body unreadable: status only */ }
            }
            var status = (int)ex.StatusCode;
            _log.LogWarning("Maxio refused {What}: HTTP {Status} {Detail}", what, status, detail);
            var message = $"Billing system could not {what}" + (detail is null ? $" (HTTP {status})." : $": {detail}");
            var mapped = status switch
            {
                404 => 404,
                401 or 403 => 502,
                429 => 503,
                >= 400 and < 500 => 422,
                _ => 502,
            };
            if (ex is ResponseDeserializationException)
            {
                message = $"Billing system returned an answer that could not be processed while trying to {what}.";
            }
            throw new ProviderException(mapped, status, message, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio timed out on {What}", what);
            throw new UnknownOutcomeException($"Billing system did not answer in time while trying to {what}; check the state before retrying.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio unreachable on {What}", what);
            throw new UnknownOutcomeException($"Billing system could not be reached while trying to {what}; the outcome is unknown.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials problem on {What}", what);
            throw new ProviderException(502, null, "Billing system is not available.", ex);
        }
    }

    private Task Call(string what, Func<Task> call, Func<ApiException, string?>? reason = null) =>
        Call<bool>(what, async () => { await call(); return true; }, reason);

    // ------------------------------------------------------------------ claims

    private async Task<T> WithClaim<T>(string key, string conflictMessage, Func<Task<T>> body)
    {
        var stale = DateTime.UtcNow - ClaimExpiry;
        var old = await _db.BillingClaims.Where(c => c.CreatedUtc < stale).ToListAsync();
        if (old.Count > 0)
        {
            _db.BillingClaims.RemoveRange(old);
            try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { /* someone else swept it */ }
        }

        var claim = new BillingClaim { Key = key, CreatedUtc = DateTime.UtcNow };
        try
        {
            _db.BillingClaims.Add(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, conflictMessage, ex);
        }

        try
        {
            return await body();
        }
        finally
        {
            try
            {
                _db.BillingClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not release claim {Key}; it expires on its own.", key);
            }
        }
    }

    // ------------------------------------------------------------------ plans

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 60 ? s[..60].Trim('-') : s;
    }

    private async Task<Dictionary<int, string>> BrandMap() =>
        (await _brands.ListAsync()).ToDictionary(b => b.Id, b => b.Brand);

    private static decimal ToPrice(long? cents) => (cents ?? 0) / 100m;

    private PlanDto? ToPlan(Product p, IReadOnlyDictionary<int, string> brands)
    {
        if (p.Id is null || p.Handle is null || p.ArchivedAt is not null) return null;
        var m = HandlePattern.Match(p.Handle);
        if (!m.Success || !brands.TryGetValue(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), out var brand)) return null;
        return new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, brand, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            p.PriceInCents ?? 0, ToPrice(p.PriceInCents), p.Interval, p.IntervalUnit?.Value);
    }

    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var brands = await BrandMap();
        var plans = new List<PlanDto>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            IReadOnlyList<ProductResponse> items;
            try
            {
                var pageNo = page;
                items = await Call("list plans", () => _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{FamilyHandle}",
                        Page = pageNo,
                        PerPage = 200,
                    }, cancellationToken: ct));
            }
            catch (ProviderException ex) when (ex.ProviderStatus == 404)
            {
                return (plans, false); // the plan family does not exist yet: nothing is offered
            }

            foreach (var item in items)
            {
                var dto = ToPlan(item.Product, brands);
                if (dto is not null) plans.Add(dto);
            }
            if (items.Count < 200) return (plans, false);
        }
        return (plans, true);
    }

    public async Task<PlanListDto> ListPlans(CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var (plans, truncated) = await OfferedPlans(cts.Token);
        return new PlanListDto(plans.OrderBy(p => p.Brand).ThenBy(p => p.Name).ToList(), truncated);
    }

    private async Task<PlanDto> OfferedPlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var (plans, truncated) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is null)
        {
            if (truncated) throw new BillingException(500, "The plan list is too large to check.");
            throw new BillingException(404, $"Plan '{handle}' is not one of the plans on offer.");
        }
        return plan;
    }

    private async Task<int> EnsureFamily(CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await Call("list plan families", () => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == FamilyHandle && f.ArchivedAt is null)?.Id;
        }

        var id = await Find();
        if (id is not null) return id.Value;
        try
        {
            return await WithClaim($"family:{FamilyHandle}", "The plan family is being created; try again.", async () =>
            {
                try
                {
                    var created = await Call("create the plan family", () => _client.ProductFamilies.CreateProductFamily(
                        new CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest
                            {
                                ProductFamily = new CreateProductFamily { Name = "eShopOnWeb plans", Handle = FamilyHandle },
                            },
                        }, cancellationToken: ct),
                        ex => ListReason<CreateProductFamilyError>(ex, e => e.TryGetErrorListResponse1(out var b) ? Reason1(b) : null));
                    return created.ProductFamily?.Id ?? throw new ProviderException(502, null, "Billing system did not return the plan family.");
                }
                catch (UnknownOutcomeException)
                {
                    return await Find() ?? throw new ProviderException(502, null, "The plan family could not be created; try again.");
                }
            });
        }
        catch (BillingException ex) when (ex is not ProviderException && ex.StatusCode == 409)
        {
            return await Find() ?? throw ex; // the other creator won
        }
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? price, string? brand, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price.Value || price > 1_000_000)
            throw new BillingException(400, "price must be a positive amount with at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");

        var brands = await _brands.ListAsync();
        var match = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? (int.TryParse(brand.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var brandId)
                ? brands.FirstOrDefault(b => b.Id == brandId) : null);
        if (match is null)
            throw new BillingException(400, $"brand '{brand}' is not a catalog brand. Valid brands: {string.Join(", ", brands.Select(b => b.Brand))}.");

        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var handle = $"b{match.Id}-{slug}";
        var cents = (long)decimal.Round(price.Value * 100m, 0);

        async Task<Product?> Existing()
        {
            try
            {
                return (await Call("look up the plan", () => _client.Products.ReadProductByHandle(
                    new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token))).Product;
            }
            catch (ProviderException ex) when (ex.ProviderStatus == 404) { return null; }
        }

        var existing = await Existing();
        if (existing is not null && existing.ArchivedAt is null)
            throw new BillingException(409, $"A plan named '{name.Trim()}' already exists for brand {match.Brand}.");

        var familyId = await EnsureFamily(token);
        _ = familyId;

        return await WithClaim($"plan:{handle}", "This plan is being created; try again.", async () =>
        {
            Product product;
            try
            {
                var created = await Call("create the plan", () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = $"handle:{FamilyHandle}",
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = $"{name.Trim()} ({match.Brand})",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false,
                        },
                    },
                }, NoRetry, token),
                    ex => ListReason<CreateProductError>(ex, e => e.TryGetErrorListResponse1(out var b) ? Reason1(b) : null));
                product = created.Product;
            }
            catch (UnknownOutcomeException)
            {
                product = await Existing()
                    ?? throw new ProviderException(502, null, "The outcome of creating the plan is unknown; list the plans to check.");
            }
            catch (ProviderException ex) when (ex.ProviderStatus == 422)
            {
                if (await Existing() is not null)
                    throw new BillingException(409, $"A plan named '{name.Trim()}' already exists for brand {match.Brand}.", ex);
                throw new BillingException(422, ex.Message, ex);
            }
            return ToPlan(product, new Dictionary<int, string> { [match.Id] = match.Brand })
                ?? throw new ProviderException(502, null, "Billing system returned an unreadable plan.");
        });
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a 3-letter ISO currency code.");
        if (price is null || price <= 0 || decimal.Round(price.Value, 2) != price.Value || price > 1_000_000)
            throw new BillingException(400, "price must be a positive amount with at most 2 decimals.");
        var code = currency.Trim().ToUpperInvariant();

        var siteCurrency = (await Call("read the billing site", () => _client.Sites.ReadSite(cancellationToken: token))).Site.Currency;
        if (string.Equals(siteCurrency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is the shop's own currency; the plan price already is in {code}.");

        var (plans, truncated) = await OfferedPlans(token);
        if (plans.All(p => p.Id != planId))
            throw truncated ? new BillingException(500, "The plan list is too large to check.")
                : new BillingException(404, $"Plan {planId} was not found.");

        var product = (await Call("read the plan", () => _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId }, cancellationToken: token))).Product;
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new ProviderException(502, null, "The plan has no default price point.");

        async Task<CurrencyPrice?> Current()
        {
            var pp = await Call("read the plan prices", () => _client.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: token));
            return pp.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        }

        static string? MapReason(ApiException ex) =>
            ListReason<CreateProductCurrencyPricesError>(ex, e => e.TryGetErrorArrayMapResponse1(out var b) && b.Errors is { Count: > 0 }
                ? string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {kv.Value}").Distinct()) : null)
            ?? ListReason<UpdateProductCurrencyPricesError>(ex, e => e.TryGetErrorArrayMapResponse1(out var b) && b.Errors is { Count: > 0 }
                ? string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {kv.Value}").Distinct()) : null);

        return await WithClaim($"cur:{planId}:{code}", "A price for this currency is being set; try again.", async () =>
        {
            var existing = await Current();
            Task Write()
            {
                if (existing?.Id is int priceId)
                {
                    return Call("update the currency price", () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = priceId, Price = (double)price.Value }],
                            },
                        }, cancellationToken: token), MapReason);
                }
                return CreateThenExact();
            }

            async Task CreateThenExact()
            {
                // The create operation takes a whole-number price; an exact fractional price is set right after.
                await Call("create the currency price", () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices =
                            [
                                new CreateProductCurrencyPrice
                                {
                                    Currency = code,
                                    Price = (int)decimal.Round(price.Value, 0, MidpointRounding.AwayFromZero),
                                    Role = CurrencyPriceRole.Baseline,
                                },
                            ],
                        },
                    }, NoRetry, token), MapReason);
            }

            try
            {
                await Write();
            }
            catch (UnknownOutcomeException)
            {
                // outcome unknown: the read below settles it
            }
            catch (ProviderException ex) when (ex.ProviderStatus is 400 or 422)
            {
                throw new BillingException(400, ex.Message, ex);
            }

            var after = await Current();
            if (after?.Id is int newId && (decimal?)after.Price != price)
            {
                try
                {
                    await Call("set the exact currency price", () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = newId, Price = (double)price.Value }],
                            },
                        }, cancellationToken: token), MapReason);
                }
                catch (ProviderException ex)
                {
                    throw new ProviderException(502, ex.ProviderStatus,
                        $"The currency price was created at {after.Price} but could not be set to {price}: {ex.Message}", ex);
                }
                after = await Current();
            }
            if (after is null || (decimal?)after.Price != price)
                throw new ProviderException(502, null, "The currency price could not be confirmed at the billing system.");
            return new CurrencyPriceDto(planId, code, price.Value);
        });
    }

    // ------------------------------------------------------------------ subscriptions

    private static bool Is(SubscriptionState? s, SubscriptionState k) => s is not null && s == k;
    private static bool IsPaused(Subscription s) => Is(s.State, SubscriptionState.OnHold) || Is(s.State, SubscriptionState.Paused);
    private static bool IsRunning(Subscription s) => Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing);
    private static bool IsCanceled(Subscription s) => Is(s.State, SubscriptionState.Canceled);
    private static bool IsFinished(Subscription s) =>
        Is(s.State, SubscriptionState.Expired) || Is(s.State, SubscriptionState.FailedToCreate);
    private static string StateText(Subscription s) => s.State?.Value ?? "unknown";

    private async Task<Subscription> Read(int id, CancellationToken ct)
    {
        var resp = await Call("read the subscription", () => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return resp.Subscription ?? throw new ProviderException(502, null, "Billing system returned no subscription.");
    }

    private async Task<Subscription> LoadOwned(int id, string caller, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await Read(id, ct);
        }
        catch (ProviderException ex) when (ex.ProviderStatus == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, caller, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is null)
            throw new ProviderException(502, null, "The billing system did not report the balance of this subscription.");
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.BalanceInCents,
            s.BalanceInCents <= 0, s.CurrentPeriodEndsAt, s.CancelAtEndOfPeriod, s.CanceledAt);
    }

    public async Task<SubscriptionDto> GetSubscription(int id, string caller, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return ToDto(await LoadOwned(id, caller, cts.Token));
    }

    public async Task<SubscriptionDto> Subscribe(string caller, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var plan = await OfferedPlanByHandle(planHandle, token);
        if (!caller.Contains('@'))
            throw new BillingException(400, "Your account has no e-mail address, which billing requires.");

        var site = (await Call("read the billing site", () => _client.Sites.ReadSite(cancellationToken: token))).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        Customer? customer = null;
        try
        {
            customer = (await Call("look up the customer", () => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: token))).Customer;
        }
        catch (ProviderException ex) when (ex.ProviderStatus == 404) { }

        if (customer?.Id is int customerId)
        {
            var subs = await Call("list your subscriptions", () => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token));
            if (subs.Any(r => r.Subscription is { } s && s.Product?.Handle == plan.Handle && !IsCanceled(s) && !IsFinished(s)))
                throw new BillingException(409, "You already have a subscription to this plan.");
        }

        var local = caller[..caller.IndexOf('@')];
        var reference = $"sub-{Guid.NewGuid():N}";

        return await WithClaim($"sub:{caller}:{plan.Handle}", "A subscription to this plan is already being created.", async () =>
        {
            Subscription? created;
            try
            {
                created = (await Call("create the subscription", () => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                                CustomerReference = customer is null ? null : caller,
                                CustomerAttributes = customer is null
                                    ? new CustomerAttributes
                                    {
                                        Reference = caller,
                                        Email = caller,
                                        FirstName = local.Length > 0 ? local : "Shopper",
                                        LastName = "Shopper",
                                    }
                                    : null,
                            },
                        },
                    }, NoRetry, token),
                    ex => ListReason<CreateSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? Reason1(b) : null))).Subscription;
            }
            catch (UnknownOutcomeException)
            {
                try
                {
                    created = (await Call("find the subscription", () => _client.Subscriptions.FindSubscription(
                        new FindSubscriptionRequest { Reference = reference }, cancellationToken: token))).Subscription;
                }
                catch (ProviderException ex) when (ex.ProviderStatus == 404)
                {
                    throw new ProviderException(502, null,
                        "The outcome of creating the subscription is unknown; check your subscriptions before retrying.");
                }
            }
            catch (ProviderException ex) when (ex.ProviderStatus is 422)
            {
                throw new BillingException(422, ex.Message, ex);
            }
            if (created?.Id is not int newId)
                throw new ProviderException(502, null, "Billing system did not return the new subscription.");
            return ToDto(await Read(newId, token));
        });
    }

    /// <summary>Runs a status write; settles ambiguous or refused outcomes by reading the subscription back.</summary>
    private async Task<Subscription> Settle(int id, string what, Func<Task> write, Func<Subscription, bool> achieved, string conflict, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (UnknownOutcomeException ex)
        {
            var s = await Read(id, ct);
            if (achieved(s)) return s;
            throw new ProviderException(502, null, $"The outcome of trying to {what} is unknown; the subscription is {StateText(s)}.", ex);
        }
        catch (ProviderException ex) when (ex.ProviderStatus is 400 or 404 or 422)
        {
            var s = await Read(id, ct);
            if (achieved(s)) return s;
            throw new BillingException(409, $"{conflict} ({ex.Message})", ex);
        }
        var after = await Read(id, ct);
        if (!achieved(after))
            throw new ProviderException(502, null, $"The billing system accepted the request to {what}, but the subscription is {StateText(after)}.");
        return after;
    }

    private static string? SubReason<TE>(ApiException ex, Func<TE, string?> f) where TE : ApiError => ListReason(ex, f);

    public async Task<SubscriptionDto> Pause(int id, string caller, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var sub = await LoadOwned(id, caller, token);
        if (IsPaused(sub)) return ToDto(sub);
        if (IsCanceled(sub) || IsFinished(sub))
            throw new BillingException(409, $"The subscription is {StateText(sub)}; restart it first.");
        var after = await Settle(id, "pause the subscription", () => Call("pause the subscription",
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, token),
            ex => SubReason<PauseSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? Reason1(b) : null)),
            IsPaused, "The subscription cannot be paused right now", token);
        return ToDto(after);
    }

    public async Task<SubscriptionDto> Resume(int id, string caller, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var sub = await LoadOwned(id, caller, token);
        if (IsRunning(sub)) return ToDto(sub);
        if (IsCanceled(sub)) throw new BillingException(409, "The subscription is canceled; restart it instead.");
        if (!IsPaused(sub)) throw new BillingException(409, $"The subscription is {StateText(sub)}, not paused.");
        var after = await Settle(id, "resume the subscription", () => Call("resume the subscription",
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, token),
            ex => SubReason<ResumeSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? Reason1(b) : null)),
            s => !IsPaused(s) && !IsCanceled(s), "The subscription cannot be resumed right now", token);
        return ToDto(after);
    }

    public async Task<SubscriptionDto> Cancel(int id, string caller, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var sub = await LoadOwned(id, caller, token);
        if (IsCanceled(sub)) return ToDto(sub);
        if (IsFinished(sub) || Is(sub.State, SubscriptionState.AwaitingSignup))
            throw new BillingException(409, $"The subscription is {StateText(sub)} and cannot be canceled.");
        var after = await Settle(id, "cancel the subscription", () => Call("cancel the subscription",
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            ex => SubReason<CancelSubscriptionError>(ex, e => e.TryGetCancelSubscriptionErrorResponse(out var b) && b.TryGetErrorListResponse1(out var l) ? Reason1(l) : null)),
            IsCanceled, "The subscription cannot be canceled right now", token);
        return ToDto(after);
    }

    private static bool CanReactivate(Subscription s) =>
        IsCanceled(s) || Is(s.State, SubscriptionState.Unpaid) || Is(s.State, SubscriptionState.TrialEnded);

    private Task<Subscription> Reactivate(int id, Subscription sub, CancellationToken token) =>
        Settle(id, "restart the subscription", () => Call("restart the subscription",
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) },
            }, cancellationToken: token),
            ex => SubReason<ReactivateSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? Reason1(b) : null)),
            s => IsRunning(s), "The subscription cannot be restarted right now", token);

    public async Task<SubscriptionDto> Restart(int id, string caller, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var sub = await LoadOwned(id, caller, token);
        if (CanReactivate(sub)) return ToDto(await Reactivate(id, sub, token));
        if (IsRunning(sub))
        {
            if (sub.CancelAtEndOfPeriod != true) return ToDto(sub);
            var kept = await Settle(id, "keep the subscription", () => Call("keep the subscription",
                () => _client.SubscriptionStatus.CancelDelayedCancellation(new CancelDelayedCancellationRequest { SubscriptionId = id }, cancellationToken: token)),
                s => s.CancelAtEndOfPeriod != true && IsRunning(s), "The scheduled cancellation cannot be removed", token);
            return ToDto(kept);
        }
        throw new BillingException(409, $"The subscription is {StateText(sub)}, not canceled.");
    }

    public async Task<SubscriptionDto> Switch(int id, string caller, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var sub = await LoadOwned(id, caller, token);
        var plan = await OfferedPlanByHandle(planHandle, token);
        if (sub.Product?.Handle == plan.Handle && !IsCanceled(sub))
            throw new BillingException(409, "The subscription is already on that plan.");
        if (IsFinished(sub) || Is(sub.State, SubscriptionState.Pending) || Is(sub.State, SubscriptionState.AwaitingSignup))
            throw new BillingException(409, $"The subscription is {StateText(sub)} and cannot be switched.");

        return await WithClaim($"switch:{id}", "A switch of this subscription is already in progress.", async () =>
        {
            var restarted = false;
            if (IsCanceled(sub))
            {
                sub = await Reactivate(id, sub, token);
                restarted = true;
                if (sub.Product?.Handle == plan.Handle) return ToDto(sub);
            }

            try
            {
                Subscription after;
                if (IsRunning(sub))
                {
                    after = await Settle(id, "switch the plan", () => Call("switch the plan", () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                            },
                        }, NoRetry, token),
                        ex => SubReason<MigrateSubscriptionProductError>(ex, e => e.TryGetErrorListResponse1(out var b) ? Reason1(b) : null)),
                        s => s.Product?.Handle == plan.Handle, "The plan cannot be switched right now", token);
                }
                else
                {
                    // paused, past due and similar states: migration needs a running subscription, a product update does not
                    after = await Settle(id, "switch the plan", () => Call("switch the plan", () => _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = plan.Handle },
                            },
                        }, cancellationToken: token),
                        ex => SubReason<UpdateSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? Reason1(b) : null)),
                        s => s.Product?.Handle == plan.Handle, "The plan cannot be switched in the current state", token);
                }
                return ToDto(after);
            }
            catch (BillingException ex) when (restarted)
            {
                throw new BillingException(ex.StatusCode,
                    $"{ex.Message} The subscription was restarted and is on its previous plan.", ex);
            }
        });
    }

    public async Task<UsageDto> Usage(int id, string caller, string? date, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        var owned = await LoadOwned(id, caller, token);

        // the billing site reports its timestamps in the site's own offset: a shopper's "day" is the site-local day
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), SiteOffset(owned));
        var until = since.AddDays(1);

        var comps = await Call("list the metered components", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));
        var metered = comps.Select(c => c.Component)
            .Where(c => c?.ComponentId is not null && c.Kind is not null && c.Kind == ComponentKind.MeteredComponent)
            .GroupBy(c => c!.ComponentId!.Value).Select(g => g.First()!).ToList();

        var result = new List<UsageComponentDto>();
        foreach (var comp in metered)
        {
            decimal total = 0;
            var entries = 0;
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { truncated = true; break; }
                var pageNo = page;
                var usages = await Call("read usage", () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = pageNo,
                    PerPage = 200,
                }, cancellationToken: token));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is { } at && (at < since || at >= until)) continue;
                    if (u.Quantity is null) continue;
                    if (u.Quantity.TryGetInt(out var qi)) total += qi;
                    else if (u.Quantity.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Float, CultureInfo.InvariantCulture, out var qd)) total += qd;
                    else continue;
                    entries++;
                }
                if (usages.Count < 200) break;
            }
            result.Add(new UsageComponentDto(comp.ComponentId!.Value, comp.Name, comp.UnitName, total, entries, truncated));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, result.Any(r => r.Truncated));
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        if (day < DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)))
            throw new BillingException(400, "date must be in the future.");

        Subscription sub;
        try { sub = await Read(id, token); }
        catch (ProviderException ex) when (ex.ProviderStatus == 404) { throw new BillingException(404, "Subscription not found."); }

        var offset = SiteOffset(sub);
        var at = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        if (at <= DateTimeOffset.UtcNow) throw new BillingException(400, "date must be in the future.");

        if (sub.Product?.Handle is null || !HandlePattern.IsMatch(sub.Product.Handle))
            throw new BillingException(404, "Subscription not found.");
        if (!IsRunning(sub) && !Is(sub.State, SubscriptionState.PastDue) && !Is(sub.State, SubscriptionState.SoftFailure))
            throw new BillingException(409,
                $"The subscription is {StateText(sub)}, so it will not be billed. The subscriber must resume or restart it first.");

        var after = await Settle(id, "set the next billing date", () => Call("set the next billing date", () => _client.Subscriptions.UpdateSubscription(
            new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: token),
            ex => SubReason<UpdateSubscriptionError>(ex, e => e.TryGetErrorListResponse1(out var b) ? Reason1(b) : null)),
            s => BilledOn(s, day, offset), "The next billing date cannot be changed", token);
        return ToDto(after);
    }

    private static TimeSpan SiteOffset(Subscription s) =>
        (s.CreatedAt ?? s.CurrentPeriodStartedAt ?? s.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;

    private static bool BilledOn(Subscription s, DateOnly day, TimeSpan offset) =>
        s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == day;
}
