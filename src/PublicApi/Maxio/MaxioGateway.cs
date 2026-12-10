using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioProductFamily = MaxioAdvancedBilling.Models.ProductFamily;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, string Brand);
public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, bool Paid, long BalanceInCents);
public record UsageLine(int ComponentId, string? ComponentName, decimal Quantity);
public record CurrencyPriceDto(int PlanId, string Currency, double Price, int PricePointId);

/// <summary>
/// The single place the application talks to Maxio. Every call shares one bounded token, every write
/// is sent without SDK retries, claimed first, and its unknown outcome settled by a re-read.
/// </summary>
public class MaxioGateway
{
    public const string FamilyPrefix = "eshop-brand-";
    public const string CustomerPrefix = "eshop-user:";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(10);
    private const int MaxProductPages = 50;
    private const int MaxUsagePages = 500;
    // Writes are never resent by the SDK; unknown outcomes are settled by re-reading.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioGateway> _logger;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly CancellationToken _requestAborted;
    private readonly CancellationTokenSource _budget;
    private CancellationToken Ct => _budget.Token;

    public MaxioGateway(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        ILogger<MaxioGateway> logger, IOptions<MaxioSettings> settings, IHttpContextAccessor accessor)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _logger = logger;
        _settings = settings;
        _requestAborted = accessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        _budget = CancellationTokenSource.CreateLinkedTokenSource(_requestAborted);
        _budget.CancelAfter(Budget);
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>Runs <paramref name="body"/> and translates every SDK failure into a <see cref="MaxioException"/>.</summary>
    public async Task<T> Run<T>(Func<Task<T>> body)
    {
        try { return await body(); }
        catch (OperationCanceledException) when (!_requestAborted.IsCancellationRequested && _budget.IsCancellationRequested)
        {
            throw new MaxioException(504, "Maxio did not answer within the time budget.");
        }
        catch (Exception ex) when (ex is not MaxioException && ex is not OperationCanceledException) { throw Translate(ex); }
    }

    private MaxioException Translate(Exception ex)
    {
        _logger.LogWarning("Maxio call failed: {Type} {Detail}", ex.GetType().Name, ex is ApiException a ? $"HTTP {(int)a.StatusCode}" : ex.Message);
        switch (ex)
        {
            case ApiException<RawError> raw: return FromStatus(raw.StatusCode, Text(raw.Error.ReadAsString()), ex);
            case ApiException<CreateSubscriptionError> e: return FromStatus(e.StatusCode, Listed(e.Error.TryGetErrorListResponse1(out var b1) ? b1 : null, e.Error), ex);
            case ApiException<UpdateSubscriptionError> e: return FromStatus(e.StatusCode, Listed(e.Error.TryGetErrorListResponse1(out var b2) ? b2 : null, e.Error), ex);
            case ApiException<PauseSubscriptionError> e: return FromStatus(e.StatusCode, Listed(e.Error.TryGetErrorListResponse1(out var b3) ? b3 : null, e.Error), ex);
            case ApiException<ResumeSubscriptionError> e: return FromStatus(e.StatusCode, Listed(e.Error.TryGetErrorListResponse1(out var b4) ? b4 : null, e.Error), ex);
            case ApiException<ReactivateSubscriptionError> e: return FromStatus(e.StatusCode, Listed(e.Error.TryGetErrorListResponse1(out var b5) ? b5 : null, e.Error), ex);
            case ApiException<MigrateSubscriptionProductError> e: return FromStatus(e.StatusCode, Listed(e.Error.TryGetErrorListResponse1(out var b6) ? b6 : null, e.Error), ex);
            case ApiException<CreateProductError> e: return FromStatus(e.StatusCode, Listed(e.Error.TryGetErrorListResponse1(out var b7) ? b7 : null, e.Error), ex);
            case ApiException<CreateProductFamilyError> e: return FromStatus(e.StatusCode, Listed(e.Error.TryGetErrorListResponse1(out var b8) ? b8 : null, e.Error), ex);
            case ApiException<CreateCustomerError> e: return FromStatus(e.StatusCode, e.Error.TryGetCustomerErrorResponse1(out var b9) ? Json(b9) : RawOf(e.Error), ex);
            case ApiException<CreateProductPricePointError> e: return FromStatus(e.StatusCode, e.Error.TryGetProductPricePointErrorResponse1(out var b10) ? Json(b10) : RawOf(e.Error), ex);
            case ApiException<CreateProductCurrencyPricesError> e: return FromStatus(e.StatusCode, e.Error.TryGetErrorArrayMapResponse1(out var b11) ? Json(b11) : RawOf(e.Error), ex);
            case ApiException<UpdateProductCurrencyPricesError> e: return FromStatus(e.StatusCode, e.Error.TryGetErrorArrayMapResponse1(out var b12) ? Json(b12) : RawOf(e.Error), ex);
            case ApiException<CancelSubscriptionError> e: return FromStatus(e.StatusCode, e.Error.TryGetCancelSubscriptionErrorResponse(out var b13) ? Json(b13) : RawOf(e.Error), ex);
            case ApiException<FindSubscriptionError> e: return FromStatus(e.StatusCode, "Subscription not found.", ex);
            case ResponseDeserializationException:
                return new MaxioException(502, "Maxio returned a response this application could not process.", ex);
            case SdkTimeoutException:
                return new MaxioException(504, "Maxio did not answer in time.", ex);
            case SdkConnectionException:
                return new MaxioException(503, "Maxio is unreachable.", ex);
            case AuthSchemeException:
                return new MaxioException(502, "Billing credentials are missing or were rejected.", ex);
            case ApiException other: return FromStatus(other.StatusCode, "Maxio refused the request.", ex);
            default: return new MaxioException(500, "Unexpected billing error.", ex);
        }
    }

    private static string RawOf(ApiError e) => e.TryGetRawError(out var raw) ? Text(raw.ReadAsString()) : "Maxio refused the request.";
    private static string Listed(ErrorListResponse1? b, ApiError e) => b is not null ? string.Join("; ", b.Errors) : RawOf(e);
    private static string Json(object o) => Text(JsonSerializer.Serialize(o));
    private static string Text(string s) => string.IsNullOrWhiteSpace(s) ? "Maxio refused the request." : (s.Length > 400 ? s[..400] : s);

    private static MaxioException FromStatus(System.Net.HttpStatusCode code, string reason, Exception inner)
    {
        var n = (int)code;
        if (n == 404) return new MaxioException(404, "Not found in Maxio: " + reason, inner);
        if (n is 401 or 403) return new MaxioException(502, "Billing credentials were rejected by Maxio.", inner);
        if (n == 429) return new MaxioException(503, "Maxio is rate limiting this application; try again shortly.", inner);
        if (n is >= 400 and < 500) return new MaxioException(n == 409 ? 409 : 422, reason, inner);
        return new MaxioException(502, "Maxio failed to process the request.", inner);
    }

    // ---------------------------------------------------------------- claims

    private async Task Claim(string operation, string key)
    {
        var existing = await _db.MaxioOperationClaims.FindAsync(new object[] { operation, key }, Ct);
        if (existing is not null && existing.State == "InFlight" && DateTimeOffset.UtcNow - existing.CreatedAt > ClaimExpiry)
        {
            _db.MaxioOperationClaims.Remove(existing);
            await _db.SaveChangesAsync(Ct);
            existing = null;
        }
        if (existing is not null) throw new MaxioException(409, "Another request for this operation is already in progress or its outcome is still being settled.");
        _db.MaxioOperationClaims.Add(new MaxioOperationClaim { Operation = operation, Key = key, CreatedAt = DateTimeOffset.UtcNow });
        try { await _db.SaveChangesAsync(Ct); }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            throw new MaxioException(409, "Another request for this operation is already in progress.");
        }
    }

    private async Task Release(string operation, string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.MaxioOperationClaims.FindAsync(new object[] { operation, key }, CancellationToken.None);
        if (row is null) return;
        _db.MaxioOperationClaims.Remove(row);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkUnknown(string operation, string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.MaxioOperationClaims.FindAsync(new object[] { operation, key }, CancellationToken.None);
        if (row is null) return;
        row.State = "Unknown";
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// claim -> SDK write (no SDK retries) -> release. A connection failure/timeout means the write may have
    /// landed: <paramref name="confirm"/> re-reads Maxio; if that cannot settle it the claim is kept as Unknown.
    /// </summary>
    private async Task Write(string operation, string key, Func<Task> write, Func<Task<bool>> confirm)
    {
        await Claim(operation, key);
        var keep = false;
        try
        {
            try { await write(); }
            catch (SdkConnectionException ex)
            {
                bool landed;
                try { landed = await confirm(); }
                catch (Exception) { landed = false; }
                if (!landed)
                {
                    keep = true;
                    _logger.LogError(ex, "Maxio write {Operation} {Key} has an unknown outcome", operation, key);
                    throw new MaxioException(503, "Maxio did not confirm the change; its outcome is unknown. Check the subscription before retrying.", ex);
                }
            }
            catch (Exception ex) when (ex is not MaxioException && ex is not OperationCanceledException)
            {
                throw Translate(ex);
            }
        }
        finally
        {
            if (keep) await MarkUnknown(operation, key); else await Release(operation, key);
        }
    }

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Products, bool Complete)> ListAllProducts()
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var items = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: Ct);
            if (items.Count == 0) return (all, true);
            all.AddRange(items.Select(i => i.Product).Where(p => p is not null)!);
        }
        return (all, false);
    }

    private static bool IsOffered(Product p) =>
        p.ArchivedAt is null && p.Handle is not null && p.ProductFamily?.Handle?.StartsWith(FamilyPrefix, StringComparison.Ordinal) == true;

    private static PlanDto ToPlan(Product p, IReadOnlyList<CatalogBrand> brands)
    {
        var idText = p.ProductFamily!.Handle![FamilyPrefix.Length..];
        var brand = int.TryParse(idText, out var id) ? brands.FirstOrDefault(b => b.Id == id)?.Brand : null;
        return new PlanDto(p.Id ?? 0, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, brand ?? p.ProductFamily.Name ?? idText);
    }

    /// <summary>GET /api/plans — the offered plans, and whether the product listing was read to its end.</summary>
    public Task<(List<PlanDto> Plans, bool Complete)> ListPlans() => Run(async () =>
    {
        var (products, complete) = await ListAllProducts();
        var brands = await _brands.ListAsync(Ct);
        return (products.Where(IsOffered).Select(p => ToPlan(p, brands)).ToList(), complete);
    });

    /// <summary>Invariant I1/I2/I6: a plan is only usable if the plans list offers it. A cut-short read refuses.</summary>
    private async Task<Product> EnsureOffered(Func<Product, bool> match, string what)
    {
        var (products, complete) = await ListAllProducts();
        var found = products.FirstOrDefault(p => IsOffered(p) && match(p));
        if (found is not null) return found;
        if (!complete) throw new MaxioException(503, "The plan list could not be read completely; try again.");
        throw new MaxioException(404, $"{what} is not a plan this shop offers.");
    }

    // ---------------------------------------------------------------- customers / ownership

    private static string CustomerReference(string userName) => CustomerPrefix + userName.Trim().ToLowerInvariant();

    private async Task<Customer?> FindCustomer(string reference)
    {
        try { return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: Ct)).Customer; }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    private async Task<int> EnsureCustomer(string userName)
    {
        var reference = CustomerReference(userName);
        var existing = await FindCustomer(reference);
        if (existing?.Id is int id) return id;

        var email = userName.Trim();
        var first = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        var created = 0;
        await Write("customer", reference,
            async () =>
            {
                var r = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference }
                    }
                }, NoRetry, Ct);
                created = r.Customer?.Id ?? 0;
            },
            async () => { created = (await FindCustomer(reference))?.Id ?? 0; return created != 0; });
        if (created == 0) throw new MaxioException(502, "Maxio did not return the customer.");
        return created;
    }

    private async Task<List<Subscription>> CustomerSubscriptions(int customerId)
    {
        var list = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: Ct);
        return list.Select(s => s.Subscription).Where(s => s is not null).ToList()!;
    }

    /// <summary>Invariant I3: the subscription must be one of the caller's own; otherwise 404.</summary>
    private async Task RequireOwned(string userName, int subscriptionId)
    {
        var customer = await FindCustomer(CustomerReference(userName));
        if (customer?.Id is not int customerId) throw new MaxioException(404, "No such subscription.");
        var subs = await CustomerSubscriptions(customerId);
        if (!subs.Any(s => s.Id == subscriptionId)) throw new MaxioException(404, "No such subscription.");
    }

    private async Task<Subscription> ReadSub(int id)
    {
        var s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct)).Subscription;
        return s ?? throw new MaxioException(502, "Maxio returned no subscription.");
    }

    private static SubscriptionDto View(Subscription s)
    {
        // paid == the shopper owes nothing. BalanceInCents is the outstanding balance; unknown is not "paid".
        if (s.BalanceInCents is not long balance) throw new MaxioException(502, "Maxio did not report the subscription balance.");
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle, s.Product?.Name, balance <= 0, balance);
    }

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State is { } st && states.Any(x => x == st);

    // ---------------------------------------------------------------- shopper features

    public Task<SubscriptionDto> Subscribe(string userName, string planHandle) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new MaxioException(400, "planHandle is required.");
        var plan = await EnsureOffered(p => p.Handle == planHandle, $"'{planHandle}'");
        var customerId = await EnsureCustomer(userName);

        var subs = await CustomerSubscriptions(customerId);
        if (subs.Any(s => s.Product?.Handle == plan.Handle && !Is(s, SubscriptionState.Canceled, SubscriptionState.Expired)))
            throw new MaxioException(409, "You already hold a subscription to this plan.");

        var site = (await _client.Sites.ReadSite(cancellationToken: Ct)).Site;
        EnsureSandboxSite(site);
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var reference = Guid.NewGuid().ToString("N");
        var createdId = 0;
        await Write("subscribe", $"{CustomerReference(userName)}:{plan.Handle}",
            async () =>
            {
                var r = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        }
                    }
                }, NoRetry, Ct);
                createdId = r.Subscription?.Id ?? 0;
            },
            async () =>
            {
                try { createdId = (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: Ct)).Subscription?.Id ?? 0; }
                catch (ApiException<FindSubscriptionError>) { createdId = 0; }
                return createdId != 0;
            });
        if (createdId == 0) throw new MaxioException(502, "Maxio did not return the subscription.");
        return View(await ReadSub(createdId));
    });

    private void EnsureSandboxSite(Site? site)
    {
        if (_settings.Value.IsSandbox && site?.Test != true)
            throw new MaxioException(503, "Maxio:Environment is a sandbox but the site is not a test site; writes are refused.");
    }

    public Task<SubscriptionDto> GetSubscription(string userName, int id) => Run(async () =>
    {
        await RequireOwned(userName, id);
        return View(await ReadSub(id));
    });

    private async Task<SubscriptionDto> Lifecycle(string userName, int id, string op, Func<Subscription, string?> gate,
        Func<Task> write, Func<Subscription, bool> done)
    {
        await RequireOwned(userName, id);
        var sub = await ReadSub(id);
        if (gate(sub) is { } refusal) throw new MaxioException(409, refusal);
        await Write(op, $"sub:{id}", write, async () => done(await ReadSub(id)));
        var after = await ReadSub(id);
        if (!done(after)) throw new MaxioException(502, $"Maxio accepted the request but the subscription is now '{after.State?.Value}'.");
        return View(after);
    }

    public Task<SubscriptionDto> Pause(string userName, int id) => Run(() => Lifecycle(userName, id, "pause",
        s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing) ? null : $"Only an active or trialing subscription can be paused (it is '{s.State?.Value}').",
        () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, Ct),
        s => Is(s, SubscriptionState.OnHold)));

    public Task<SubscriptionDto> Resume(string userName, int id) => Run(() => Lifecycle(userName, id, "resume",
        s => Is(s, SubscriptionState.OnHold) ? null : $"Only a paused subscription can be resumed (it is '{s.State?.Value}').",
        () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, Ct),
        s => !Is(s, SubscriptionState.OnHold)));

    public Task<SubscriptionDto> Cancel(string userName, int id) => Run(() => Lifecycle(userName, id, "cancel",
        s => Is(s, SubscriptionState.Canceled) ? "The subscription is already cancelled." : null,
        () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, Ct),
        s => Is(s, SubscriptionState.Canceled)));

    public Task<SubscriptionDto> Restart(string userName, int id) => Run(() => Lifecycle(userName, id, "restart",
        s => Is(s, SubscriptionState.Canceled) ? null : $"Only a cancelled subscription can be restarted (it is '{s.State?.Value}').",
        // PreserveBalance keeps what the shopper owed at cancellation instead of silently wiping it.
        () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            { SubscriptionId = id, Body = new ReactivateSubscriptionRequest { PreserveBalance = true } }, NoRetry, Ct),
        s => !Is(s, SubscriptionState.Canceled)));

    public Task<SubscriptionDto> Switch(string userName, int id, string planHandle) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new MaxioException(400, "planHandle is required.");
        await RequireOwned(userName, id);
        var plan = await EnsureOffered(p => p.Handle == planHandle, $"'{planHandle}'");
        var sub = await ReadSub(id);
        if (sub.Product?.Handle == plan.Handle && !Is(sub, SubscriptionState.Canceled))
            throw new MaxioException(409, "The subscription is already on this plan.");

        Func<Subscription, bool> done = s => s.Product?.Handle == plan.Handle && !Is(s, SubscriptionState.Canceled);
        if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
        {
            await Write("switch", $"sub:{id}",
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                    }
                }, NoRetry, Ct),
                async () => done(await ReadSub(id)));
        }
        else if (Is(sub, SubscriptionState.Canceled))
        {
            // A cancelled subscription cannot be migrated: change its product, then reactivate it on the new plan.
            await Write("switch", $"sub:{id}",
                async () =>
                {
                    await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                    }, NoRetry, Ct);
                    await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                        { SubscriptionId = id, Body = new ReactivateSubscriptionRequest { PreserveBalance = true } }, NoRetry, Ct);
                },
                async () => done(await ReadSub(id)));
        }
        else throw new MaxioException(409, $"A subscription that is '{sub.State?.Value}' cannot be switched.");

        var after = await ReadSub(id);
        if (!done(after)) throw new MaxioException(502, $"Maxio accepted the change but the subscription is '{after.State?.Value}' on '{after.Product?.Handle}'.");
        return View(after);
    });

    public Task<(DateOnly Date, decimal Total, List<UsageLine> Lines)> Usage(string userName, int id, DateOnly date) => Run(async () =>
    {
        await RequireOwned(userName, id);
        var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: Ct);
        var metered = comps.Select(c => c.Component).Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent).ToList();
        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var lines = new List<UsageLine>();
        foreach (var c in metered)
        {
            decimal sum = 0;
            var ended = false;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = since.AddDays(1),
                    Page = page,
                    PerPage = 200,
                }, cancellationToken: Ct);
                if (usages.Count == 0) { ended = true; break; }
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // since/until are date-only and until is inclusive of its midnight: keep only the requested day.
                    if (u?.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != date) continue;
                    sum += Quantity(u.Quantity);
                }
            }
            if (!ended) throw new MaxioException(503, "Usage for this day is too large to total completely; try again later.");
            lines.Add(new UsageLine(c!.ComponentId!.Value, c.Name, sum));
        }
        return (date, lines.Sum(l => l.Quantity), lines);
    });

    private static decimal Quantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw new MaxioException(502, "Maxio returned a usage quantity this application cannot read.");
    }

    // ---------------------------------------------------------------- staff features

    private static string Slug(string s)
    {
        var chars = s.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<MaxioProductFamily?> FindFamily(string handle)
    {
        var all = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: Ct);
        return all.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle);
    }

    public Task<PlanDto> CreatePlan(string name, decimal monthlyPrice, string brandName) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(brandName)) throw new MaxioException(400, "brand is required.");
        var cents = monthlyPrice * 100m;
        if (monthlyPrice < 0 || cents != decimal.Truncate(cents)) throw new MaxioException(400, "monthlyPrice must be zero or more with at most two decimals.");

        var brands = await _brands.ListAsync(Ct);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, brandName.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new MaxioException(400, $"'{brandName}' is not a brand in the shop's catalog.");

        var familyHandle = FamilyPrefix + brand.Id;
        if (await FindFamily(familyHandle) is null)
        {
            try
            {
                await Write("family", familyHandle,
                    () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle } }
                    }, NoRetry, Ct),
                    async () => await FindFamily(familyHandle) is not null);
            }
            catch (MaxioException ex) when (ex.Status == 409)
            {
                if (await FindFamily(familyHandle) is null) throw; // not created concurrently: a real refusal
            }
        }

        var handle = Slug(brand.Brand) + "-" + Slug(name);
        Product? product = null;
        await Write("plan", handle,
            async () =>
            {
                product = (await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, NoRetry, Ct)).Product;
            },
            async () =>
            {
                try { product = (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: Ct)).Product; }
                catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return false; }
                return product is not null;
            });
        if (product is null) throw new MaxioException(502, "Maxio did not return the plan.");
        // The product response's family block may be thin; the plan's brand is the one the staff member named.
        return new PlanDto(product.Id ?? 0, product.Handle ?? handle, product.Name ?? name.Trim(), cents / 100m, brand.Brand);
    });

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string currency, double price) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new MaxioException(400, "currency is required.");
        if (price < 0 || double.IsNaN(price) || double.IsInfinity(price)) throw new MaxioException(400, "price must be zero or more.");
        currency = currency.Trim().ToUpperInvariant();

        var plan = await EnsureOffered(p => p.Id == planId, $"Plan {planId}");
        var site = (await _client.Sites.ReadSite(cancellationToken: Ct)).Site;
        EnsureSandboxSite(site);
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new MaxioException(400, $"{currency} is the site's primary currency; the plan's own price already applies.");
        if (site?.NonPrimaryCurrencies?.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)) != true)
            throw new MaxioException(400, $"{currency} is not a currency this site is set up to price in.");

        async Task<ProductPricePoint> ReadPoint(int pricePointId) => (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: Ct)).PricePoint
            ?? throw new MaxioException(502, "Maxio returned no price point.");
        async Task<int?> DefaultPointId() => (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: Ct)).Product?.DefaultProductPricePointId;

        var pricePoint = await ReadPoint(plan.DefaultProductPricePointId ?? throw new MaxioException(409, "The plan has no default price point."));
        if (pricePoint.UseSiteExchangeRate == true)
        {
            // Prices derived from the exchange rate cannot be set by hand: move the plan to a fixed-price point first.
            var oldId = pricePoint.Id;
            await Write("pricepoint", $"{planId}",
                async () =>
                {
                    var created = await _client.ProductPricePoints.CreateProductPricePoint(new CreateProductPricePointOperationRequest
                    {
                        ProductId = planId,
                        Body = new CreateProductPricePointRequest
                        {
                            PricePoint = new CreateProductPricePoint
                            {
                                Name = plan.Name + " (fixed)", Handle = plan.Handle + "-fixed", PriceInCents = plan.PriceInCents ?? 0,
                                Interval = 1, IntervalUnit = IntervalUnit.Month, UseSiteExchangeRate = false,
                            }
                        }
                    }, NoRetry, Ct);
                    var newId = created.PricePoint?.Id ?? throw new MaxioException(502, "Maxio did not return the new price point.");
                    await _client.ProductPricePoints.PromoteProductPricePointToDefault(new PromoteProductPricePointToDefaultRequest
                        { ProductId = planId, PricePointId = newId }, NoRetry, Ct);
                },
                async () => await DefaultPointId() is int d && d != oldId);
            pricePoint = await ReadPoint(await DefaultPointId() ?? throw new MaxioException(502, "Maxio did not return the default price point."));
        }

        var ppId = pricePoint.Id ?? throw new MaxioException(502, "Maxio returned a price point without an id.");
        bool Same(CurrencyPrice c) => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase);
        var row = pricePoint.CurrencyPrices?.FirstOrDefault(Same);
        await Write("currency", $"{planId}:{currency}",
            async () =>
            {
                if (row?.Id is int rowId)
                {
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = rowId, Price = price }] }
                    }, NoRetry, Ct);
                    return;
                }
                // Create takes a whole number; a fractional price is then set exactly through the update.
                await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Round(price), Role = CurrencyPriceRole.Baseline }]
                    }
                }, NoRetry, Ct);
                if (price != Math.Round(price))
                {
                    var created = (await ReadPoint(ppId)).CurrencyPrices?.FirstOrDefault(Same);
                    if (created?.Id is int createdId)
                        await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = ppId,
                            Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = createdId, Price = price }] }
                        }, NoRetry, Ct);
                }
            },
            async () => (await ReadPoint(ppId)).CurrencyPrices?.Any(c => Same(c) && c.Price == price) == true);

        var final = (await ReadPoint(ppId)).CurrencyPrices?.FirstOrDefault(Same);
        if (final?.Price is not double stored) throw new MaxioException(502, "Maxio did not report the stored currency price.");
        return new CurrencyPriceDto(planId, currency, stored, ppId);
    });

    public Task<(int SubscriptionId, DateOnly Date)> SetNextBillingDate(int id, DateOnly date) => Run(async () =>
    {
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new MaxioException(400, "The next billing date must be in the future.");
        var sub = await ReadSub(id);
        if (sub.Customer?.Reference?.StartsWith(CustomerPrefix, StringComparison.Ordinal) != true)
            throw new MaxioException(404, "No such shop subscription.");
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
            throw new MaxioException(409, $"The next billing date of a '{sub.State?.Value}' subscription cannot be changed.");

        // Noon in the site's own zone (taken from the subscription's timestamps) so the date cannot slip a day.
        var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        Func<Subscription, bool> done = s => (s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.DateTime) == date)
            || (s.CurrentPeriodEndsAt is { } c && DateOnly.FromDateTime(c.DateTime) == date);
        await Write("nextbilling", $"sub:{id}",
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, NoRetry, Ct),
            async () => done(await ReadSub(id)));
        if (!done(await ReadSub(id))) throw new MaxioException(502, "Maxio accepted the date but did not apply it.");
        return (id, date);
    });
}
