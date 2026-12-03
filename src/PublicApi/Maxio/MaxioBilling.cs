using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record).
/// Every public member bounds the whole call (including SDK retries) with one budget and
/// reports anything the app cannot carry out as a <see cref="BillingException"/> (4xx/5xx with a reason).
/// </summary>
public class MaxioBilling
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);
    private const int MaxPages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _brands = brands;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>The Maxio customer reference of the caller: the JWT user name, trimmed and lower-cased.</summary>
    public static string CallerReference(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BillingException(401, "The token carries no user name.");
        }
        return name.Trim().ToLowerInvariant();
    }

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> body, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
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
            case ResponseDeserializationException de:
                _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", de.StatusCode);
                return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                var reason = Reason(api);
                _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", status, api.Method, api.RequestUri, Trunc(reason));
                if (status >= 500)
                {
                    return new BillingException(502, "The billing system failed to process the request.", ex);
                }
                return status switch
                {
                    401 or 403 => new BillingException(502, "The billing system rejected this application's credentials.", ex),
                    429 => new BillingException(503, "The billing system is busy; try again shortly.", ex),
                    404 => new BillingException(404, reason ?? "Not found in the billing system.", ex),
                    422 => new BillingException(409, reason ?? "The billing system refused the request in the current state.", ex),
                    _ => new BillingException(400, reason ?? $"The billing system refused the request (HTTP {status}).", ex),
                };
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio timed out");
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new BillingException(502, "The billing system is unreachable.", ex);
            default:
                _logger.LogError(ex, "Maxio call failed");
                return new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    private static string? Trunc(string? s) => s is { Length: > 500 } ? s[..500] : s;

    private static string? Errs(ErrorListResponse1? l) => l is null ? null : string.Join("; ", l.Errors);

    private static string? Reason(ApiException ex) => ex switch
    {
        ApiException<RawError> e => RawReason(e.Error),
        ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
        ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
        ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
        ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
        ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
        ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
        ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
        _ => null,
    };

    private static string? RawReason(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsStatus(Exception ex, HttpStatusCode code) => ex is ApiException a && a.StatusCode == code;

    // --- claims: claim -> SDK call -> record the result / release

    private async Task<bool> TryClaim(string key, CancellationToken ct)
    {
        _db.MaxioClaims.Add(new MaxioClaim { Key = key });
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // the store refused the second claim
            foreach (var e in _db.ChangeTracker.Entries<MaxioClaim>().Where(e => e.Entity.Key == key && e.State == EntityState.Added).ToList())
            {
                e.State = EntityState.Detached;
            }
            return false;
        }
    }

    private async Task Release(string key)
    {
        var existing = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
        if (existing is not null)
        {
            _db.MaxioClaims.Remove(existing);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task Record(string key, string result)
    {
        var existing = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
        if (existing is not null)
        {
            existing.Result = result;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task<string?> ClaimResult(string key)
        => (await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None))?.Result;

    /// <summary>Serialises writes on one resource: a concurrent second request is refused with 409.</summary>
    private async Task<T> Exclusive<T>(string key, Func<Task<T>> body, CancellationToken ct)
    {
        if (!await TryClaim(key, ct))
        {
            throw new BillingException(409, "Another request on this resource is in progress; try again shortly.");
        }
        try
        {
            return await body();
        }
        finally
        {
            await Release(key);
        }
    }

    // ------------------------------------------------------------------ plans (offered)

    private async Task<Dictionary<string, CatalogBrand>> BrandsByName(CancellationToken ct)
    {
        var all = await _brands.ListAsync(ct);
        return all.GroupBy(b => b.Brand, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    private async Task<List<ProductFamily>> BrandFamilies(IEnumerable<string> brandNames, CancellationToken ct)
    {
        var names = new HashSet<string>(brandNames, StringComparer.OrdinalIgnoreCase);
        var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
        return families
            .Select(f => f.ProductFamily)
            .Where(f => f is { Id: not null, ArchivedAt: null } && f.Name is not null && names.Contains(f.Name))
            .Select(f => f!)
            .ToList();
    }

    private static PlanDto ToPlan(Product p, string? brand) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description,
        (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value, brand ?? p.ProductFamily?.Name);

    private async Task<List<Product>> OfferedProducts(CancellationToken ct)
    {
        var brands = await BrandsByName(ct);
        var result = new List<Product>();
        foreach (var family in await BrandFamilies(brands.Keys, ct))
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages)
                {
                    throw new BillingException(502, "The plan list is incomplete; try again later.");
                }
                var batch = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Page = page,
                    PerPage = 200,
                }, cancellationToken: ct);
                if (batch.Count == 0)
                {
                    break;
                }
                result.AddRange(batch.Select(b => b.Product).Where(p => p is { ArchivedAt: null, Handle: not null }).Select(p => p!));
            }
        }
        return result;
    }

    public Task<IReadOnlyList<PlanDto>> ListPlans(CancellationToken ct) => Run<IReadOnlyList<PlanDto>>(async c =>
    {
        var offered = await OfferedProducts(c);
        return offered.Select(p => ToPlan(p, null)).ToList();
    }, ct);

    private static async Task<Product> RequireOffered(Func<Task<List<Product>>> offered, string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "A plan handle is required.");
        }
        var plan = (await offered()).FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        return plan ?? throw new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    // ------------------------------------------------------------------ customers

    private async Task<int> EnsureCustomer(string reference, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var existing = await FindCustomer(reference, ct);
            if (existing is not null)
            {
                return existing.Value;
            }

            var claimKey = $"customer:{reference}";
            if (!await TryClaim(claimKey, ct))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct); // the winner is creating it; re-read
                continue;
            }

            try
            {
                var user = await _users.FindByNameAsync(reference);
                var email = user?.Email ?? (reference.Contains('@') ? reference : null);
                if (string.IsNullOrWhiteSpace(email))
                {
                    throw new BillingException(400, "The signed-in user has no email address to bill.");
                }
                var first = reference.Split('@')[0];
                try
                {
                    var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference },
                        },
                    }, cancellationToken: ct);
                    var id = created.Customer.Id;
                    if (id is null) throw new BillingException(502, "The billing system returned no customer id.");
                    await Record(claimKey, id.Value.ToString(CultureInfo.InvariantCulture));
                    return id.Value;
                }
                catch (SdkConnectionException)
                {
                    // outcome unknown: settle by re-reading with the reference we sent
                    var settled = await FindCustomer(reference, CancellationToken.None);
                    if (settled is not null)
                    {
                        return settled.Value;
                    }
                    throw;
                }
            }
            catch (Exception)
            {
                await Release(claimKey);
                throw;
            }
        }
        throw new BillingException(409, "The customer record is being created; try again shortly.");
    }

    private async Task<int?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException ex) when (IsStatus(ex, HttpStatusCode.NotFound))
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ subscriptions

    private static SubscriptionDto ToDto(Subscription s) => new(
        s.Id ?? 0,
        s.State?.Value,
        s.Product?.Handle,
        s.Product?.Name,
        (s.BalanceInCents ?? 0) <= 0,
        s.BalanceInCents ?? 0,
        s.CurrentPeriodEndsAt,
        s.CanceledAt);

    private async Task<Subscription> Read(int id, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Reads the subscription and answers 404 unless it belongs to the caller.</summary>
    private async Task<Subscription> Owned(int id, string reference, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await Read(id, ct);
        }
        catch (ApiException ex) when (IsStatus(ex, HttpStatusCode.NotFound))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        return sub;
    }

    private static bool Is(Subscription s, params SubscriptionState[] states)
        => s.State is not null && states.Any(x => x.Value == s.State.Value);

    private static bool IsLive(Subscription s) => Is(s, SubscriptionState.Active, SubscriptionState.Trialing);

    public Task<SubscriptionDto> Subscribe(ClaimsPrincipal user, string? planHandle, CancellationToken ct) => Run(async c =>
    {
        var reference = CallerReference(user);
        var plan = await RequireOffered(() => OfferedProducts(c), planHandle);
        var handle = plan.Handle!;
        var customerId = await EnsureCustomer(reference, c);

        var claimKey = $"subscribe:{reference}:{handle.ToLowerInvariant()}";
        if (!await TryClaim(claimKey, c))
        {
            var existing = await ClaimResult(claimKey);
            throw new BillingException(409, $"Already subscribed to plan '{handle}'" + (existing is null ? " (request in progress)." : $" (subscription {existing}); restart or switch it."));
        }

        var subRef = "eshop-" + Guid.NewGuid().ToString("N");
        try
        {
            var site = await _client.Sites.ReadSite(cancellationToken: c);
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = subRef,
                    },
                },
            }, cancellationToken: c);
            var id = created.Subscription?.Id ?? throw new BillingException(502, "The billing system returned no subscription id.");
            await Record(claimKey, id.ToString(CultureInfo.InvariantCulture));
            return ToDto(await Read(id, c));
        }
        catch (SdkConnectionException)
        {
            // outcome unknown: look for the subscription carrying the reference we sent
            var found = await FindSubscriptionByReference(customerId, subRef);
            if (found?.Id is { } foundId)
            {
                await Record(claimKey, foundId.ToString(CultureInfo.InvariantCulture));
                return ToDto(found);
            }
            await Release(claimKey);
            throw new BillingException(502, "The billing system did not confirm the subscription; nothing was created.");
        }
        catch (Exception)
        {
            if (await ClaimResult(claimKey) is null)
            {
                await Release(claimKey);
            }
            throw;
        }
    }, ct);

    private async Task<Subscription?> FindSubscriptionByReference(int customerId, string subRef)
    {
        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var list = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest { CustomerId = customerId, Page = page, PerPage = 200 }, cancellationToken: CancellationToken.None);
                if (list.Count == 0) return null;
                var hit = list.Select(l => l.Subscription).FirstOrDefault(s => s?.Reference == subRef);
                if (hit is not null) return hit;
            }
        }
        catch (SdkException)
        {
            // still unknown
        }
        return null;
    }

    public Task<SubscriptionDto> GetSubscription(ClaimsPrincipal user, int id, CancellationToken ct) => Run(async c =>
        ToDto(await Owned(id, CallerReference(user), c)), ct);

    /// <summary>Runs a state write; when its outcome is unknown, re-reads and accepts it if the state is as promised.</summary>
    private async Task<SubscriptionDto> Write(int id, Func<Task> write, Func<Subscription, bool> done, string shortfall, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (SdkException ex)
        {
            Subscription? now = null;
            try { now = await Read(id, CancellationToken.None); } catch (SdkException) { }
            if (now is not null && done(now))
            {
                return ToDto(now);
            }
            throw Translate(ex);
        }
        var after = await Read(id, ct);
        if (!done(after))
        {
            throw new BillingException(502, shortfall);
        }
        return ToDto(after);
    }

    public Task<SubscriptionDto> Pause(ClaimsPrincipal user, int id, CancellationToken ct) => Run(async c =>
    {
        var sub = await Owned(id, CallerReference(user), c);
        if (!IsLive(sub))
        {
            throw new BillingException(409, $"Only an active subscription can be paused (it is {sub.State?.Value}).");
        }
        return await Exclusive($"pause:{id}", () => Write(id,
            async () => await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            s => Is(s, SubscriptionState.OnHold),
            "The subscription is not paused.", c), c);
    }, ct);

    public Task<SubscriptionDto> Resume(ClaimsPrincipal user, int id, CancellationToken ct) => Run(async c =>
    {
        var sub = await Owned(id, CallerReference(user), c);
        if (Is(sub, SubscriptionState.Canceled))
        {
            throw new BillingException(409, "The subscription is canceled; restart it instead.");
        }
        if (!Is(sub, SubscriptionState.OnHold))
        {
            throw new BillingException(409, $"Only a paused subscription can be resumed (it is {sub.State?.Value}).");
        }
        return await Exclusive($"resume:{id}", () => Write(id,
            async () => await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            IsLive, "The subscription is not resumed.", c), c);
    }, ct);

    public Task<SubscriptionDto> Cancel(ClaimsPrincipal user, int id, CancellationToken ct) => Run(async c =>
    {
        var sub = await Owned(id, CallerReference(user), c);
        if (Is(sub, SubscriptionState.Canceled))
        {
            throw new BillingException(409, "The subscription is already canceled.");
        }
        if (Is(sub, SubscriptionState.Expired, SubscriptionState.FailedToCreate))
        {
            throw new BillingException(409, $"A {sub.State?.Value} subscription cannot be canceled.");
        }
        return await Exclusive($"cancel:{id}", () => Write(id,
            async () => await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
            s => Is(s, SubscriptionState.Canceled), "The subscription is not canceled.", c), c);
    }, ct);

    private Task Reactivate(int id, CancellationToken c) => _client.SubscriptionStatus.ReactivateSubscription(
        new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
        }, cancellationToken: c);

    public Task<SubscriptionDto> Restart(ClaimsPrincipal user, int id, CancellationToken ct) => Run(async c =>
    {
        var sub = await Owned(id, CallerReference(user), c);
        if (!Is(sub, SubscriptionState.Canceled))
        {
            throw new BillingException(409, $"Only a canceled subscription can be restarted (it is {sub.State?.Value}).");
        }
        return await Exclusive($"restart:{id}", () => Write(id,
            () => Reactivate(id, c), IsLive, "The subscription is not active again.", c), c);
    }, ct);

    public Task<SubscriptionDto> Switch(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct) => Run(async c =>
    {
        var sub = await Owned(id, CallerReference(user), c);
        var plan = await RequireOffered(() => OfferedProducts(c), planHandle);
        var handle = plan.Handle!;
        if (string.Equals(sub.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(409, "The subscription is already on this plan.");
        }
        bool OnPlan(Subscription s) => string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase);

        return await Exclusive($"switch:{id}", async () =>
        {
            if (IsLive(sub))
            {
                return await Write(id,
                    async () => await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } },
                    }, cancellationToken: c),
                    s => OnPlan(s) && IsLive(s), "The subscription is not on the new plan.", c);
            }

            Task ChangeProduct() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
            }, cancellationToken: c);

            if (Is(sub, SubscriptionState.PastDue, SubscriptionState.SoftFailure, SubscriptionState.Unpaid, SubscriptionState.AwaitingSignup, SubscriptionState.Pending, SubscriptionState.Suspended))
            {
                return await Write(id, ChangeProduct, OnPlan, "The subscription is not on the new plan.", c);
            }
            if (Is(sub, SubscriptionState.OnHold))
            {
                return await Write(id, ChangeProduct, s => OnPlan(s) && Is(s, SubscriptionState.OnHold), "The subscription is not on the new plan.", c);
            }
            if (Is(sub, SubscriptionState.Canceled, SubscriptionState.TrialEnded))
            {
                return await Write(id, async () =>
                {
                    await ChangeProduct();
                    await Reactivate(id, c);
                }, s => OnPlan(s) && IsLive(s), "The subscription is not on the new plan and active.", c);
            }
            throw new BillingException(409, $"A {sub.State?.Value} subscription cannot be switched.");
        }, c);
    }, ct);

    // ------------------------------------------------------------------ usage for a day

    public Task<UsageDto> UsageForDay(ClaimsPrincipal user, int id, string? date, CancellationToken ct) => Run(async c =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        }
        await Owned(id, CallerReference(user), c);

        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id, InUse = true }, cancellationToken: c);

        // Both bounds are midnights in the site's time zone and until_date excludes its own day, so ask for [day, day+1)
        // and keep only usages created on the day itself (read in the offset Maxio reports).
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsageDto>();
        foreach (var comp in components.Select(x => x.Component).Where(x => x is { ComponentId: not null, ArchivedAt: null } && x.Kind?.Value == ComponentKind.MeteredComponent.Value))
        {
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MaxPages)
                {
                    throw new BillingException(502, "The usage list is incomplete; try again later.");
                }
                var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = 200,
                }, cancellationToken: c);
                if (batch.Count == 0) break;
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, Quantity(u.Quantity), u.Memo));
                }
            }
            result.Add(new ComponentUsageDto(comp!.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result);
    }, ct);

    private static decimal Quantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff: plans

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, string? brand, CancellationToken ct) => Run(async c =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be positive with at most 2 decimals.");
        if ((brandId is null) == string.IsNullOrWhiteSpace(brand))
            throw new BillingException(400, "Give exactly one of brandId or brand.");

        var catalog = await _brands.ListAsync(c);
        var chosen = brandId is not null
            ? catalog.FirstOrDefault(b => b.Id == brandId)
            : catalog.FirstOrDefault(b => string.Equals(b.Brand, brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (chosen is null) throw new BillingException(400, "The brand is not one in the shop catalog.");

        var family = (await BrandFamilies(new[] { chosen.Brand }, c)).FirstOrDefault();
        if (family is null)
        {
            var familyKey = $"family:{chosen.Id}";
            if (await TryClaim(familyKey, c))
            {
                try
                {
                    var created = await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = chosen.Brand, Handle = $"eshop-brand-{chosen.Id}" },
                        },
                    }, cancellationToken: c);
                    family = created.ProductFamily;
                }
                catch (SdkConnectionException)
                {
                    family = (await BrandFamilies(new[] { chosen.Brand }, CancellationToken.None)).FirstOrDefault();
                    if (family is null) throw;
                }
                finally
                {
                    await Release(familyKey);
                }
            }
            else
            {
                family = (await BrandFamilies(new[] { chosen.Brand }, c)).FirstOrDefault();
            }
            if (family?.Id is null) throw new BillingException(409, "The brand's product family is being created; try again shortly.");
        }

        var handle = "eshop-" + Slug(name);
        var planKey = $"plan:{handle}";
        if (!await TryClaim(planKey, c)) throw new BillingException(409, $"A plan with handle '{handle}' already exists.");
        try
        {
            var cents = (long)decimal.Round(monthlyPrice.Value * 100m);
            var created = await _client.Products.CreateProduct(new CreateProductRequest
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
                        Handle = handle,
                    },
                },
            }, cancellationToken: c);
            await Record(planKey, (created.Product.Id ?? 0).ToString(CultureInfo.InvariantCulture));
            return ToPlan(created.Product, chosen.Brand);
        }
        catch (SdkConnectionException)
        {
            try
            {
                var found = await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: CancellationToken.None);
                return ToPlan(found.Product, chosen.Brand);
            }
            catch (SdkException)
            {
                await Release(planKey);
                throw;
            }
        }
        catch (Exception)
        {
            await Release(planKey);
            throw;
        }
    }, ct);

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Run(async c =>
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw new BillingException(400, "currency must be a 3-letter ISO code.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be positive.");
        var code = currency.Trim().ToUpperInvariant();

        Product product;
        try
        {
            product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: c)).Product;
        }
        catch (ApiException ex) when (IsStatus(ex, HttpStatusCode.NotFound))
        {
            throw new BillingException(404, "Plan not found.");
        }
        var brands = await BrandsByName(c);
        if (product.ArchivedAt is not null || product.ProductFamily?.Name is null || !brands.ContainsKey(product.ProductFamily.Name))
            throw new BillingException(404, "Plan not found.");

        var site = await _client.Sites.ReadSite(cancellationToken: c);
        if (site.Site.NonPrimaryCurrencies?.Any(x => string.Equals(x, code, StringComparison.OrdinalIgnoreCase)) != true)
            throw new BillingException(400, $"{code} is not a currency this site prices in (other than its primary currency).");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        var key = $"currency:{pricePointId}:{code}";
        if (!await TryClaim(key, c)) throw new BillingException(409, "This plan's currency price is being updated; try again shortly.");
        try
        {
            bool Same(CurrencyPrice? p) => p?.Price is { } v && Math.Abs((decimal)v - price.Value) <= 0.005m;

            var existing = await FindCurrencyPrice(planId, pricePointId, code, c);
            if (existing?.Id is { } existingId)
            {
                await UpdatePrice(pricePointId, existingId, price.Value, c);
            }
            else
            {
                await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = code, Price = (int)decimal.Round(price.Value), Role = CurrencyPriceRole.Baseline } },
                    },
                }, cancellationToken: c);
            }

            var readBack = await FindCurrencyPrice(planId, pricePointId, code, c);
            if (!Same(readBack) && readBack?.Id is { } rid)
            {
                await UpdatePrice(pricePointId, rid, price.Value, c);
                readBack = await FindCurrencyPrice(planId, pricePointId, code, c);
            }
            if (!Same(readBack))
                throw new BillingException(502, "The billing system did not store the requested price.");
            return new CurrencyPriceDto(planId, code, (decimal)readBack!.Price!.Value);
        }
        finally
        {
            await Release(key);
        }
    }, ct);

    private Task UpdatePrice(int pricePointId, int currencyPriceId, decimal price, CancellationToken c)
        => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
        {
            ProductPricePointId = pricePointId,
            Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price } } },
        }, cancellationToken: c);

    private async Task<CurrencyPrice?> FindCurrencyPrice(int productId, int pricePointId, string code, CancellationToken ct)
    {
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new BillingException(502, "The price point list is incomplete; try again later.");
            var r = await _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
            {
                ProductId = productId,
                CurrencyPrices = true,
                Page = page,
                PerPage = 200,
            }, cancellationToken: ct);
            if (r.PricePoints.Count == 0) return null;
            var point = r.PricePoints.FirstOrDefault(p => p.Id == pricePointId);
            if (point is not null)
            {
                return point.CurrencyPrices?.FirstOrDefault(cp => string.Equals(cp.Currency, code, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    // ------------------------------------------------------------------ staff: next billing date

    public Task<NextBillingDateDto> SetNextBillingDate(int id, DateTimeOffset? requested, CancellationToken ct) => Run(async c =>
    {
        if (requested is null) throw new BillingException(400, "nextBillingDate is required.");
        if (requested <= DateTimeOffset.UtcNow) throw new BillingException(400, "nextBillingDate must be in the future.");

        Subscription sub;
        try { sub = await Read(id, c); }
        catch (ApiException ex) when (IsStatus(ex, HttpStatusCode.NotFound)) { throw new BillingException(404, "Subscription not found."); }

        if (Is(sub, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.TrialEnded, SubscriptionState.Unpaid, SubscriptionState.FailedToCreate, SubscriptionState.Pending, SubscriptionState.AwaitingSignup))
            throw new BillingException(409, $"A {sub.State?.Value} subscription is not billed; restart it first.");

        bool Matches(Subscription s) => s.CurrentPeriodEndsAt is { } e
            && (Math.Abs((e - requested.Value).TotalMinutes) < 1 || DateOnly.FromDateTime(e.DateTime) == DateOnly.FromDateTime(requested.Value.DateTime));

        return await Exclusive($"nextbilling:{id}", async () =>
        {
            var dto = await Write(id, async () =>
            {
                if (Is(sub, SubscriptionState.OnHold))
                {
                    await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c);
                }
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = requested } },
                }, cancellationToken: c);
            }, s => Matches(s) && !Is(s, SubscriptionState.OnHold), "The next billing date was not applied.", c);
            return new NextBillingDateDto(id, dto.CurrentPeriodEndsAt, dto.State);
        }, c);
    }, ct);
}
