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
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>An outcome the app answers with a 4xx/5xx status and a reason.</summary>
public sealed class MaxioApiException : Exception
{
    public int StatusCode { get; }
    public MaxioApiException(int statusCode, string message) : base(message) { StatusCode = statusCode; }
}

public sealed record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice,
    int? Interval, string? IntervalUnit, string? Brand, int? ProductFamilyId);

public sealed record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public sealed record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, int? PlanId, bool Paid,
    long BalanceInCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt, bool CancelAtEndOfPeriod);

public sealed record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity);

public sealed record UsageDto(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<UsageComponentDto> Components);

public sealed record CurrencyPriceDto(int PlanId, string Currency, double Price);

/// <summary>All Maxio calls of the application. Maxio is the system of record; nothing is copied locally.</summary>
public class MaxioBilling
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioClaims _claims;
    private readonly CatalogContext _catalog;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, MaxioClaims claims, CatalogContext catalog, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _claims = claims;
        _catalog = catalog;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (MaxioApiException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioApiException(504, "The billing provider did not answer in time.");
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    private MaxioApiException Translate(SdkException ex)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new MaxioApiException(504, "The billing provider did not answer in time.");
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new MaxioApiException(502, "The billing provider is unreachable.");
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new MaxioApiException(502, "The billing provider is unavailable.");
            case ApiException api:
                var status = (int)api.StatusCode;
                var detail = ErrorDetail(api);
                _logger.LogWarning("Maxio answered {Status}: {Detail}", status, detail);
                if (status is 401 or 403) return new MaxioApiException(502, "The billing provider is unavailable.");
                if (status == 429) return new MaxioApiException(503, "The billing provider is busy, try again later.");
                if (status is >= 400 and < 500)
                    return new MaxioApiException(status == 422 ? 422 : status, "Billing provider refused the request: " + detail);
                return new MaxioApiException(502, "The billing provider failed to process the request.");
            default:
                return new MaxioApiException(502, "The billing provider failed to process the request.");
        }
    }

    private static string ErrorDetail(ApiException api)
    {
        static string Join(ErrorListResponse1 e) => string.Join("; ", e.Errors ?? Array.Empty<string>());
        switch (api)
        {
            case ApiException<RawError> raw: return Trim(raw.Error.ReadAsString());
            case ApiException<CreateProductError> e when e.Error.TryGetErrorListResponse1(out var v): return Join(v);
            case ApiException<CreateProductFamilyError> e when e.Error.TryGetErrorListResponse1(out var v): return Join(v);
            case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var v): return Join(v);
            case ApiException<UpdateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var v): return Join(v);
            case ApiException<PauseSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var v): return Join(v);
            case ApiException<ResumeSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var v): return Join(v);
            case ApiException<ReactivateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var v): return Join(v);
            case ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponse1(out var v): return Trim(v.Errors?.ToString() ?? "invalid customer");
            case ApiException<CreateProductCurrencyPricesError> e when e.Error.TryGetErrorArrayMapResponse1(out var v): return Trim(string.Join("; ", (v.Errors ?? new Dictionary<string, System.Text.Json.JsonElement>()).Select(k => k.Key + ": " + k.Value)));
            case ApiException<UpdateProductCurrencyPricesError> e when e.Error.TryGetErrorArrayMapResponse1(out var v): return Trim(string.Join("; ", (v.Errors ?? new Dictionary<string, System.Text.Json.JsonElement>()).Select(k => k.Key + ": " + k.Value)));
            default: return "HTTP " + (int)api.StatusCode;
        }
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    private static bool IsRawStatus(SdkException ex, int status) => ex is ApiException<RawError> r && (int)r.StatusCode == status;

    private static string StateOf(Subscription s) => s.State?.Value ?? "";

    private static bool Is(Subscription s, SubscriptionState state) => s.State != null && s.State == state;

    private static string Slug(string s)
    {
        var slug = Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? "x" : slug;
    }

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Products, bool Truncated)> OfferedProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var list = await _client.Products.ListProducts(new MaxioAdvancedBilling.Requests.Products.ListProductsRequest
            {
                Page = page,
                PerPage = PerPage
            }, cancellationToken: ct);
            all.AddRange(list.Select(p => p.Product).Where(p => p.ArchivedAt == null));
            if (list.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description,
        (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value,
        p.ProductFamily?.Name, p.ProductFamily?.Id);

    public Task<PlanListDto> ListPlans(CancellationToken ct) => Run(async token =>
    {
        var (products, truncated) = await OfferedProducts(token);
        return new PlanListDto(products.Select(ToPlan).ToList(), truncated);
    }, ct);

    /// <summary>The set of plans the shop offers; a handle outside it is never accepted. Fails closed when the list was cut short.</summary>
    private async Task<List<Product>> RequireCompleteOffer(CancellationToken ct)
    {
        var (products, truncated) = await OfferedProducts(ct);
        if (truncated) throw new MaxioApiException(502, "The list of plans is too long to verify.");
        return products;
    }

    private static Product FindPlan(List<Product> offered, string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new MaxioApiException(400, "A plan handle is required.");
        return offered.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new MaxioApiException(404, $"Plan '{handle}' is not offered.");
    }

    // ---------------------------------------------------------------- customer + ownership

    private async Task<Customer?> FindCustomer(string userName, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct);
            return r.Customer;
        }
        catch (SdkException ex) when (IsRawStatus(ex, 404))
        {
            return null;
        }
    }

    private async Task<Customer> GetOrCreateCustomer(string userName, CancellationToken ct)
    {
        var existing = await FindCustomer(userName, ct);
        if (existing != null) return existing;

        var key = "customer:" + userName.ToLowerInvariant();
        if (!await _claims.TryClaimAsync(key, ct))
        {
            // Another request is creating this customer: wait for it instead of creating a second one.
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                existing = await FindCustomer(userName, ct);
                if (existing != null) return existing;
            }
            throw new MaxioApiException(409, "Your billing account is being created, try again shortly.");
        }

        try
        {
            var local = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
            var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var first = parts.Length > 0 ? parts[0] : local;
            var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Shopper";
            var email = userName.Contains('@') ? userName : userName + "@example.com";
            try
            {
                var created = await _client.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = userName }
                    }
                }, cancellationToken: ct);
                return created.Customer;
            }
            catch (SdkConnectionException)
            {
                // Outcome unknown: settle it by re-reading by the reference we sent.
                var found = await FindCustomer(userName, ct);
                if (found != null) return found;
                throw;
            }
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }

    private async Task<(Subscription Sub, Customer Customer)> Owned(string userName, int subscriptionId, CancellationToken ct)
    {
        var notFound = new MaxioApiException(404, "Subscription not found.");
        var customer = await FindCustomer(userName, ct) ?? throw notFound;
        Subscription sub;
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
            sub = r.Subscription ?? throw notFound;
        }
        catch (SdkException ex) when (IsRawStatus(ex, 404))
        {
            throw notFound;
        }
        if (sub.Customer?.Id == null || sub.Customer.Id != customer.Id) throw notFound;
        return (sub, customer);
    }

    private async Task<Subscription> Reread(int id, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription ?? throw new MaxioApiException(502, "The billing provider returned no subscription.");
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents == null)
            throw new MaxioApiException(502, "The billing provider did not report the subscription balance.");
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.Product?.Id,
            s.BalanceInCents.Value <= 0, s.BalanceInCents.Value, s.NextAssessmentAt, s.CurrentPeriodEndsAt,
            s.CancelAtEndOfPeriod == true);
    }

    // ---------------------------------------------------------------- shopper features

    public Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct) => Run(async token =>
    {
        var offered = await RequireCompleteOffer(token);
        var plan = FindPlan(offered, planHandle);
        var customer = await GetOrCreateCustomer(userName, token);

        var mine = await _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: token);
        if (mine.Any(s => s.Subscription != null && s.Subscription.Product?.Handle == plan.Handle && !Is(s.Subscription, SubscriptionState.Canceled)))
            throw new MaxioApiException(409, "You already hold a subscription to this plan; restart or switch it instead.");

        var site = (await _client.Sites.ReadSite(cancellationToken: token)).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var claimKey = $"sub:{userName.ToLowerInvariant()}:{plan.Handle}";
        if (!await _claims.TryClaimAsync(claimKey, token))
            throw new MaxioApiException(409, "A subscription to this plan is already being created.");

        var reference = Guid.NewGuid().ToString("N");
        var settled = false;
        try
        {
            try
            {
                var created = await _client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customer.Id,
                            PaymentCollectionMethod = method,
                            Reference = reference
                        }
                    }
                }, cancellationToken: token);
                return ToDto(created.Subscription ?? throw new MaxioApiException(502, "The billing provider returned no subscription."));
            }
            catch (SdkConnectionException)
            {
                // Outcome unknown: look the subscription up by the reference we sent.
                try
                {
                    var found = await _client.Subscriptions.FindSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: token);
                    if (found.Subscription != null) return ToDto(found.Subscription);
                }
                catch (ApiException<FindSubscriptionError>) { /* 404: it was not created */ }
                catch (SdkException)
                {
                    await _claims.MarkUnknownAsync(claimKey); // could not settle; claim expires on its own
                    settled = true;
                    throw new MaxioApiException(503, "The outcome of the subscription request could not be confirmed.");
                }
                throw;
            }
        }
        finally
        {
            if (!settled) await _claims.ReleaseAsync(claimKey);
        }
    }, ct);

    public Task<SubscriptionDto> GetSubscription(string userName, int id, CancellationToken ct) => Run(async token =>
    {
        var (sub, _) = await Owned(userName, id, token);
        return ToDto(sub);
    }, ct);

    public Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct) => Run(async token =>
    {
        var (sub, _) = await Owned(userName, id, token);
        if (!Is(sub, SubscriptionState.Active))
            throw new MaxioApiException(409, $"Only an active subscription can be paused (it is {StateOf(sub)}).");
        if (sub.NextAssessmentAt != null && sub.NextAssessmentAt.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new MaxioApiException(409, "A subscription cannot be paused within 24 hours of its next billing date.");
        return await StatusChange(id, async () =>
            await _client.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            s => Is(s, SubscriptionState.OnHold), token);
    }, ct);

    public Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct) => Run(async token =>
    {
        var (sub, _) = await Owned(userName, id, token);
        if (!Is(sub, SubscriptionState.OnHold))
            throw new MaxioApiException(409, $"Only a paused subscription can be resumed (it is {StateOf(sub)}).");
        return await StatusChange(id, async () =>
            await _client.SubscriptionStatus.ResumeSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            s => !Is(s, SubscriptionState.OnHold), token);
    }, ct);

    public Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct) => Run(async token =>
    {
        var (sub, _) = await Owned(userName, id, token);
        if (Is(sub, SubscriptionState.Canceled))
            throw new MaxioApiException(409, "The subscription is already cancelled.");
        return await StatusChange(id, async () =>
            await _client.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            s => Is(s, SubscriptionState.Canceled), token);
    }, ct);

    public Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct) => Run(async token =>
    {
        var (sub, _) = await Owned(userName, id, token);
        if (Is(sub, SubscriptionState.Canceled))
        {
            return await StatusChange(id, async () =>
                await _client.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) }
                }, cancellationToken: token),
                s => !Is(s, SubscriptionState.Canceled), token);
        }
        if (sub.CancelAtEndOfPeriod == true && (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)))
        {
            return await StatusChange(id, async () =>
                await _client.SubscriptionStatus.CancelDelayedCancellation(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelDelayedCancellationRequest { SubscriptionId = id }, cancellationToken: token),
                s => s.CancelAtEndOfPeriod != true, token);
        }
        throw new MaxioApiException(409, $"Only a cancelled subscription can be restarted (it is {StateOf(sub)}).");
    }, ct);

    /// <summary>Runs a status write; if the connection fails the outcome is settled by re-reading the subscription.</summary>
    private async Task<SubscriptionDto> StatusChange(int id, Func<Task> write, Func<Subscription, bool> achieved, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (SdkConnectionException)
        {
            var now = await Reread(id, ct);
            if (!achieved(now)) throw;
            return ToDto(now);
        }
        return ToDto(await Reread(id, ct));
    }

    public Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken ct) => Run(async token =>
    {
        var offered = await RequireCompleteOffer(token);
        var plan = FindPlan(offered, planHandle);
        var (sub, _) = await Owned(userName, id, token);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new MaxioApiException(409, "The subscription is already on this plan.");

        var update = new UpdateSubscription { ProductHandle = plan.Handle };
        if (sub.NextProductId != null) update = update with { NextProductId = "" }; // drop a scheduled delayed change
        try
        {
            await _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = update }
            }, cancellationToken: token);
        }
        catch (SdkConnectionException)
        {
            var now = await Reread(id, token);
            if (!string.Equals(now.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)) throw;
        }
        var after = await Reread(id, token);
        if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new MaxioApiException(502, "The billing provider did not apply the plan change.");
        return ToDto(after);
    }, ct);

    public Task<UsageDto> Usage(string userName, int id, DateOnly day, CancellationToken ct) => Run(async token =>
    {
        await Owned(userName, id, token);
        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token);

        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var result = new List<UsageComponentDto>();
        foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
        {
            decimal sum = 0;
            var complete = false;
            for (var page = 1; page <= MaxPages && !complete; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage
                }, cancellationToken: token);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // The calendar date of the timestamp as Maxio reports it (the site's zone).
                    if (u.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    sum += QuantityOf(u.Quantity);
                }
                complete = usages.Count < PerPage;
            }
            if (!complete) throw new MaxioApiException(502, "Usage is too large to total.");
            result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.Name, c.UnitName, sum));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result.Sum(r => r.Quantity), result);
    }, ct);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        throw new MaxioApiException(502, "The billing provider returned an unreadable usage quantity.");
    }

    // ---------------------------------------------------------------- staff features

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, string? brandName, CancellationToken ct) => Run(async token =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioApiException(400, "A plan name is required.");
        if (monthlyPrice == null || monthlyPrice < 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new MaxioApiException(400, "The monthly price must be zero or more with at most two decimals.");
        if (brandId == null && string.IsNullOrWhiteSpace(brandName))
            throw new MaxioApiException(400, "A brand is required.");

        // The brand must be one of the shop's catalog brands.
        var brands = await _catalog.CatalogBrands.AsNoTracking().ToListAsync(token);
        var brand = brandId != null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brandName!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null) throw new MaxioApiException(400, "The brand is not in the shop catalog.");

        var familyId = await EnsureFamily(brand.Id, brand.Brand, token);
        var handle = $"{Slug(brand.Brand)}-{Slug(name)}";
        try
        {
            await _client.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token);
            throw new MaxioApiException(409, $"A plan named '{name.Trim()}' already exists for this brand.");
        }
        catch (SdkException ex) when (IsRawStatus(ex, 404)) { /* free to use */ }

        var claimKey = "plan:" + handle;
        if (!await _claims.TryClaimAsync(claimKey, token))
            throw new MaxioApiException(409, "This plan is already being created.");
        var settled = false;
        try
        {
            try
            {
                var created = await _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            PriceInCents = (long)(monthlyPrice.Value * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, cancellationToken: token);
                return ToPlan(created.Product);
            }
            catch (SdkConnectionException)
            {
                try
                {
                    var found = await _client.Products.ReadProductByHandle(
                        new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token);
                    return ToPlan(found.Product);
                }
                catch (SdkException)
                {
                    await _claims.MarkUnknownAsync(claimKey);
                    settled = true;
                    throw new MaxioApiException(503, "The outcome of the plan creation could not be confirmed.");
                }
            }
        }
        finally
        {
            if (!settled) await _claims.ReleaseAsync(claimKey);
        }
    }, ct);

    private async Task<int> FindFamily(string handle, CancellationToken ct)
    {
        var families = await _client.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        var f = families.Select(x => x.ProductFamily).FirstOrDefault(x => x != null && x.Handle == handle);
        return f?.Id ?? 0;
    }

    private async Task<int> EnsureFamily(int brandId, string brandName, CancellationToken ct)
    {
        var handle = $"brand-{brandId}";
        var existing = await FindFamily(handle, ct);
        if (existing != 0) return existing;

        var claimKey = "family:" + brandId;
        if (!await _claims.TryClaimAsync(claimKey, ct))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                existing = await FindFamily(handle, ct);
                if (existing != 0) return existing;
            }
            throw new MaxioApiException(409, "The brand is being set up, try again shortly.");
        }
        try
        {
            try
            {
                var created = await _client.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
                }, cancellationToken: ct);
                return created.ProductFamily?.Id ?? throw new MaxioApiException(502, "The billing provider returned no product family.");
            }
            catch (SdkConnectionException)
            {
                existing = await FindFamily(handle, ct);
                if (existing != 0) return existing;
                throw;
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Run(async token =>
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new MaxioApiException(400, "A three-letter currency code is required.");
        if (price == null || price < 0) throw new MaxioApiException(400, "A price of zero or more is required.");
        var code = currency.Trim().ToUpperInvariant();

        var offered = await RequireCompleteOffer(token);
        var plan = offered.FirstOrDefault(p => p.Id == planId) ?? throw new MaxioApiException(404, "Plan not found.");

        var site = (await _client.Sites.ReadSite(cancellationToken: token)).Site;
        if (!(site?.NonPrimaryCurrencies ?? Array.Empty<string>()).Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new MaxioApiException(400, $"{code} is not a currency enabled on the billing site.");
        var pricePointId = plan.DefaultProductPricePointId ?? throw new MaxioApiException(409, "The plan has no default price point.");

        ProductPricePoint? pp = null;
        for (var page = 1; page <= 10 && pp == null; page++)
        {
            var r = await _client.ProductPricePoints.ListProductPricePoints(new MaxioAdvancedBilling.Requests.ProductPricePoints.ListProductPricePointsRequest
            {
                ProductId = planId,
                Page = page,
                PerPage = PerPage,
                CurrencyPrices = true
            }, cancellationToken: token);
            pp = r.PricePoints.FirstOrDefault(x => x.Id == pricePointId);
            if (r.PricePoints.Count < PerPage) break;
        }
        if (pp == null) throw new MaxioApiException(502, "The plan's default price point could not be read.");
        if (pp.UseSiteExchangeRate == true)
            throw new MaxioApiException(409, "This plan's prices follow the site exchange rate and cannot be set by hand.");

        var existing = (pp.CurrencyPrices ?? Array.Empty<CurrencyPrice>())
            .Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList();

        var claimKey = $"currency:{planId}:{code}";
        if (!await _claims.TryClaimAsync(claimKey, token))
            throw new MaxioApiException(409, "A price for this currency is already being set.");
        try
        {
            try
            {
                if (existing.Count > 0)
                {
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = existing.Where(e => e.Id != null)
                                .Select(e => new UpdateCurrencyPrice { Id = e.Id!.Value, Price = (double)price.Value }).ToList()
                        }
                    }, cancellationToken: token);
                }
                else
                {
                    if (price.Value != decimal.Truncate(price.Value))
                        throw new MaxioApiException(400, "The first price for a currency must be a whole number of currency units.");
                    var roles = new List<CreateProductCurrencyPrice>
                    {
                        new() { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline }
                    };
                    if ((pp.TrialPriceInCents ?? 0) > 0)
                        roles.Add(new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Trial });
                    if ((pp.InitialChargeInCents ?? 0) > 0)
                        roles.Add(new CreateProductCurrencyPrice { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Initial });
                    await _client.ProductPricePoints.CreateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest { CurrencyPrices = roles }
                    }, cancellationToken: token);
                }
            }
            catch (SdkConnectionException) { /* settled by the re-read below */ }

            // Read back what Maxio holds; this also settles an unknown outcome.
            var back = await _client.ProductPricePoints.ListProductPricePoints(new MaxioAdvancedBilling.Requests.ProductPricePoints.ListProductPricePointsRequest
            {
                ProductId = planId,
                PerPage = PerPage,
                CurrencyPrices = true
            }, cancellationToken: token);
            var stored = back.PricePoints.FirstOrDefault(x => x.Id == pricePointId)?.CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && (c.Role == null || c.Role == CurrencyPriceRole.Baseline));
            if (stored?.Price == null) throw new MaxioApiException(503, "The outcome of the currency price could not be confirmed.");
            return new CurrencyPriceDto(planId, code, stored.Price.Value);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }, ct);

    public Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct) => Run(async token =>
    {
        Subscription sub;
        try { sub = await Reread(id, token); }
        catch (SdkException ex) when (IsRawStatus(ex, 404)) { throw new MaxioApiException(404, "Subscription not found."); }

        if (!(Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)) || sub.CancelAtEndOfPeriod == true)
            throw new MaxioApiException(409, $"A subscription that is {StateOf(sub)} or ending will not be billed on a chosen date.");
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new MaxioApiException(400, "The next billing date must be in the future.");

        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        try
        {
            await _client.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: token);
        }
        catch (SdkConnectionException) { /* settled by the re-read below */ }

        var after = await Reread(id, token);
        var ok = (after.NextAssessmentAt != null && DateOnly.FromDateTime(after.NextAssessmentAt.Value.DateTime) == date)
              || (after.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.DateTime) == date);
        if (!ok)
            throw new MaxioApiException(502, $"The billing provider did not apply the date (next billing {after.NextAssessmentAt:O}, period ends {after.CurrentPeriodEndsAt:O}).");
        return ToDto(after);
    }, ct);
}
