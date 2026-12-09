using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using M = MaxioAdvancedBilling;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place that calls Maxio. Every SDK failure leaves here as a <see cref="BillingException"/>
/// carrying a 4xx/5xx status and a caller-safe reason.
/// </summary>
public class BillingService
{
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(100);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _log = log;
    }

    // ---------------------------------------------------------------- error boundary

    private static string? Join(ErrorListResponse1? v) => v == null ? null : string.Join("; ", v.Errors);

    private static string? Join(ErrorArrayMapResponse1? v) =>
        v?.Errors == null ? null : string.Join("; ", v.Errors.Select(e => $"{e.Key}: {e.Value}"));

    private BillingException FromStatus(int status, string? detail, Exception ex)
    {
        _log.LogWarning("Maxio answered {Status}: {Detail}", status, detail);
        return status switch
        {
            401 or 403 => new BillingException(502, "The billing system is misconfigured or refused the request.", ex),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", ex),
            404 => new BillingException(404, detail ?? "Not found in the billing system.", ex),
            422 => new BillingException(422, detail ?? "The billing system refused the request.", ex),
            >= 400 and < 500 => new BillingException(status, detail ?? "The billing system refused the request.", ex),
            _ => new BillingException(502, "The billing system failed to process the request.", ex),
        };
    }

    /// <summary>Runs one SDK call (Case B operation), translating failures.</summary>
    private Task<T> Call<T>(Func<Task<T>> call, Func<Task<T?>>? settle = null) where T : class =>
        Guard(async () =>
        {
            try { return await call(); }
            catch (ApiException<RawError> ex) { throw FromStatus((int)ex.StatusCode, null, ex); }
        }, settle);

    /// <summary>Runs one SDK call (Case A operation), reading the typed 422 detail.</summary>
    private Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, string?> detail, Func<Task<T?>>? settle = null)
        where T : class where TErr : ApiError =>
        Guard(async () =>
        {
            try { return await call(); }
            catch (ApiException<TErr> ex) { throw FromStatus((int)ex.StatusCode, detail(ex.Error), ex); }
        }, settle);

    private async Task<T> Guard<T>(Func<Task<T>> run, Func<Task<T?>>? settle) where T : class
    {
        try { return await run(); }
        catch (BillingException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio returned an unreadable body (status {Status})", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 400 and < 500) throw FromStatus((int)ex.StatusCode, null, ex);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex) { throw FromStatus((int)ex.StatusCode, null, ex); }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio connection failure");
            if (settle != null)
            {
                // The write may have landed: settle it by re-reading before answering.
                try
                {
                    var found = await settle();
                    if (found != null) return found;
                }
                catch (Exception settleEx) when (settleEx is not OperationCanceledException)
                {
                    _log.LogError(settleEx, "Could not settle the unknown outcome");
                }
            }
            throw new BillingException(502, "The billing system did not answer; the outcome is unknown, check the subscription before retrying.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "The billing system is misconfigured.", ex);
        }
    }

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Products, bool Truncated)> LoadPlans(CancellationToken ct)
    {
        var all = new List<Product>();
        for (int page = 1; page <= MaxPages; page++)
        {
            int p = page;
            var batch = await Call(() => _client.Products.ListProducts(
                new M.Requests.Products.ListProductsRequest { Page = p, PerPage = PerPage }, cancellationToken: ct));
            foreach (var item in batch)
                if (item.Product is { Id: not null } prod && prod.ArchivedAt == null) all.Add(prod);
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private static PlanDto ToPlan(Product p)
    {
        int? brandId = null;
        string? handle = p.ProductFamily?.Handle;
        if (handle != null && handle.StartsWith("brand-", StringComparison.Ordinal) && int.TryParse(handle.AsSpan(6), out var id))
            brandId = id;
        return new PlanDto(p.Id!.Value, p.Handle, p.Name, p.Description, (p.PriceInCents ?? 0) / 100m,
            p.Interval, p.IntervalUnit?.Value, brandId == null ? null : p.ProductFamily?.Name, brandId);
    }

    public Task<PlanListResponse> ListPlans(CancellationToken ct) => Budget(async t =>
    {
        var (products, truncated) = await LoadPlans(t);
        return new PlanListResponse(products.Select(ToPlan).ToList(), truncated);
    }, ct);

    private async Task<Product> ResolvePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "The plan handle is required.");
        var (products, truncated) = await LoadPlans(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(502, "The plan list is too large to verify the plan.");
        throw new BillingException(404, $"No plan with handle '{handle}' is offered.");
    }

    // ---------------------------------------------------------------- budget & claims

    private static async Task<T> Budget<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try { return await work(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system took too long to answer.");
        }
    }

    /// <summary>Claims an operation before it is sent. The primary key refuses a second claim.</summary>
    private async Task<bool> TryClaim(string key, CancellationToken ct)
    {
        _db.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key });
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            foreach (var e in _db.ChangeTracker.Entries<MaxioWriteClaim>().Where(e => e.Entity.Key == key && e.State == EntityState.Added).ToList())
                e.State = EntityState.Detached;
            return false;
        }
    }

    private async Task Release(string key)
    {
        var row = await _db.MaxioWriteClaims.FindAsync(key);
        if (row != null) { _db.MaxioWriteClaims.Remove(row); await _db.SaveChangesAsync(); }
    }

    private async Task SetClaimExternalId(string key, string externalId)
    {
        var row = await _db.MaxioWriteClaims.FindAsync(key);
        if (row != null) { row.ExternalId = externalId; await _db.SaveChangesAsync(); }
    }

    // ---------------------------------------------------------------- subscriptions

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.Id == null) throw new BillingException(502, "The billing system returned a subscription without an id.");
        if (s.BalanceInCents == null) throw new BillingException(502, "The billing system did not report the subscription balance.");
        return new SubscriptionDto(s.Id.Value, s.State?.Value, s.Product?.Id, s.Product?.Handle, s.Product?.Name,
            s.BalanceInCents.Value, s.BalanceInCents.Value <= 0, s.CurrentPeriodEndsAt?.ToString("yyyy-MM-dd"),
            s.CancelAtEndOfPeriod ?? false);
    }

    private Task<Subscription> ReadSub(int id, CancellationToken ct) => Call(async () =>
    {
        var r = await _client.Subscriptions.ReadSubscription(new M.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    });

    /// <summary>Loads a subscription and proves it belongs to the caller: anything else answers 404.</summary>
    private async Task<Subscription> LoadOwned(int id, string shopper, CancellationToken ct)
    {
        var sub = await ReadSub(id, ct);
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static bool Is(SubscriptionState? s, SubscriptionState x) => s != null && s == x;

    /// <summary>Re-reads a subscription after an unknown outcome; null when it is not in the wanted state.</summary>
    private async Task<SubscriptionResponse?> Settled(int id, Func<Subscription, bool> done)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var s = await _client.Subscriptions.ReadSubscription(new M.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: cts.Token);
        return s.Subscription != null && done(s.Subscription) ? s : null;
    }

    public Task<SubscriptionDto> Subscribe(string shopper, string? planHandle, string? email, CancellationToken ct) => Budget(async t =>
    {
        var plan = await ResolvePlan(planHandle, t);
        var claim = $"sub:{shopper}:{plan.Id}";
        if (!await TryClaim(claim, t))
            throw new BillingException(409, "A subscription to this plan is already being created.");
        try
        {
            var customerId = await EnsureCustomer(shopper, email, t);

            var existing = await Call(() => _client.Customers.ListCustomerSubscriptions(
                new M.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t));
            if (existing.Any(e => e.Subscription?.Product?.Id == plan.Id
                                  && !Is(e.Subscription.State, SubscriptionState.Canceled) && !Is(e.Subscription.State, SubscriptionState.Expired)))
                throw new BillingException(409, "You already have a subscription to this plan.");

            var site = await Call(() => _client.Sites.ReadSite(cancellationToken: t));
            var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var started = DateTimeOffset.UtcNow.AddMinutes(-1);
            var created = await Call<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new M.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductId = plan.Id,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                        }
                    }
                }, NoRetry, t),
                e => Join(e.TryGetErrorListResponse1(out var v) ? v : null),
                async () =>
                {
                    // Unknown outcome: look the subscription up by customer + plan.
                    var list = await _client.Customers.ListCustomerSubscriptions(
                        new M.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: CancellationToken.None);
                    return list.FirstOrDefault(e => e.Subscription?.Product?.Id == plan.Id && e.Subscription.CreatedAt >= started);
                });
            var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            await SetClaimExternalId(claim, sub.Id?.ToString() ?? "");
            _log.LogInformation("Subscribed {Shopper} to plan {Plan}: subscription {Id}", shopper, plan.Handle, sub.Id);
            return ToDto(sub);
        }
        finally
        {
            await Release(claim); // the claim only spans the write; sequential repeats are caught by the existing-subscription check
        }
    }, ct);

    private async Task<int> EnsureCustomer(string shopper, string? email, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(new M.Requests.Customers.ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct);
            if (found.Customer?.Id is int id) return id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { /* absent: create below */ }
        catch (ResponseDeserializationException ex) { throw new BillingException(502, "The billing system returned a response that could not be processed.", ex); }
        catch (ApiException ex) { throw FromStatus((int)ex.StatusCode, null, ex); }
        catch (SdkException ex) { throw new BillingException(502, "The billing system is unavailable.", ex); }

        var addr = email;
        if (string.IsNullOrWhiteSpace(addr))
        {
            var user = await _users.FindByNameAsync(shopper);
            addr = user?.Email ?? (shopper.Contains('@') ? shopper : null);
        }
        if (string.IsNullOrWhiteSpace(addr)) throw new BillingException(422, "Your account has no email address, which billing requires.");
        var local = addr.Split('@')[0];
        if (local.Length == 0) local = "shopper";

        var created = await Call<CustomerResponse, CreateCustomerError>(
            () => _client.Customers.CreateCustomer(new M.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = local, Email = addr, Reference = shopper }
                }
            }, NoRetry, ct),
            e => e.TryGetCustomerErrorResponse1(out var v) ? v.Errors?.ToString() : null,
            async () => await _client.Customers.ReadCustomerByReference(new M.Requests.Customers.ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: CancellationToken.None));
        return created.Customer?.Id ?? throw new BillingException(502, "The billing system returned no customer.");
    }

    public Task<SubscriptionDto> Get(string shopper, int id, CancellationToken ct) => Budget(async t =>
        ToDto(await LoadOwned(id, shopper, t)), ct);

    public Task<SubscriptionDto> Pause(string shopper, int id, CancellationToken ct) => Budget(async t =>
    {
        var s = await LoadOwned(id, shopper, t);
        if (Is(s.State, SubscriptionState.OnHold)) throw new BillingException(409, "The subscription is already paused.");
        if (!(Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing) || Is(s.State, SubscriptionState.PastDue) || Is(s.State, SubscriptionState.SoftFailure)))
            throw new BillingException(409, $"A subscription in state '{s.State?.Value}' cannot be paused.");
        var r = await Call<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new M.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            e => Join(e.TryGetErrorListResponse1(out var v) ? v : null),
            () => Settled(id, x => Is(x.State, SubscriptionState.OnHold)));
        return ToDto(r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
    }, ct);

    public Task<SubscriptionDto> Resume(string shopper, int id, CancellationToken ct) => Budget(async t =>
    {
        var s = await LoadOwned(id, shopper, t);
        if (!Is(s.State, SubscriptionState.OnHold)) throw new BillingException(409, "Only a paused subscription can be resumed.");
        var r = await Call<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new M.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            e => Join(e.TryGetErrorListResponse1(out var v) ? v : null),
            () => Settled(id, x => !Is(x.State, SubscriptionState.OnHold)));
        return ToDto(r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
    }, ct);

    public Task<SubscriptionDto> Cancel(string shopper, int id, CancellationToken ct) => Budget(async t =>
    {
        var s = await LoadOwned(id, shopper, t);
        if (Is(s.State, SubscriptionState.Canceled)) throw new BillingException(409, "The subscription is already cancelled.");
        var r = await Call<SubscriptionResponse, CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new M.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            e => e.TryGetCancelSubscriptionErrorResponse(out var v) ? v.ToString() : null,
            () => Settled(id, x => Is(x.State, SubscriptionState.Canceled)));
        return ToDto(r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
    }, ct);

    public Task<SubscriptionDto> Restart(string shopper, int id, CancellationToken ct) => Budget(async t =>
    {
        var s = await LoadOwned(id, shopper, t);
        if (!(Is(s.State, SubscriptionState.Canceled) || Is(s.State, SubscriptionState.Unpaid) || Is(s.State, SubscriptionState.TrialEnded) || Is(s.State, SubscriptionState.Expired)))
            throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        var r = await Call<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new M.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = M.Models.AnyOf.Resume.Bool(true) }
            }, NoRetry, t),
            e => Join(e.TryGetErrorListResponse1(out var v) ? v : null),
            () => Settled(id, x => !Is(x.State, SubscriptionState.Canceled)));
        return ToDto(r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
    }, ct);

    public Task<SubscriptionDto> Switch(string shopper, int id, string? planHandle, CancellationToken ct) => Budget(async t =>
    {
        var s = await LoadOwned(id, shopper, t);
        var plan = await ResolvePlan(planHandle, t);
        if (s.Product?.Id == plan.Id) throw new BillingException(409, "The subscription is already on that plan.");

        Func<Task<SubscriptionResponse?>> settle = () => Settled(id, x => x.Product?.Id == plan.Id);

        if (Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing))
        {
            await Call<SubscriptionResponse, MigrateSubscriptionProductError>(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new M.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductId = plan.Id, PreservePeriod = true }
                    }
                }, NoRetry, t),
                e => Join(e.TryGetErrorListResponse1(out var v) ? v : null), settle);
        }
        else
        {
            await Call<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new M.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                }, NoRetry, t),
                e => Join(e.TryGetErrorListResponse1(out var v) ? v : null), settle);
        }

        var after = await ReadSub(id, t);
        if (after.Product?.Id != plan.Id)
            throw new BillingException(502, "The billing system accepted the switch but the subscription is not on the new plan.");
        return ToDto(after);
    }, ct);

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> Usage(string shopper, int id, DateOnly day, CancellationToken ct) => Budget(async t =>
    {
        await LoadOwned(id, shopper, t);
        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new M.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
        var metered = comps.Select(c => c.Component)
            .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null).ToList();

        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<UsageComponentDto>();
        bool truncated = false;
        foreach (var c in metered)
        {
            int componentId = c!.ComponentId!.Value;
            decimal qty = 0;
            for (int page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                int p = page;
                var usages = await Call(() => _client.SubscriptionComponents.ListUsages(new M.Requests.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = M.Models.AnyOf.SubscriptionIdOrReference.Int(id),
                    ComponentId = M.Models.AnyOf.ComponentIdModel.Int(componentId),
                    // Maxio filters by UTC date while each usage's day is read in the site's offset:
                    // ask for a wider window and keep only the requested day below.
                    SinceDate = since.AddDays(-1),
                    UntilDate = since.AddDays(2),
                    Page = p,
                    PerPage = PerPage,
                }, cancellationToken: t));
                foreach (var u in usages)
                {
                    var us = u.Usage;
                    if (us?.CreatedAt == null || DateOnly.FromDateTime(us.CreatedAt.Value.DateTime) != day) continue;
                    qty += ReadQty(us.Quantity);
                }
                if (usages.Count < PerPage) break;
            }
            result.Add(new UsageComponentDto(componentId, c.ComponentHandle, c.Name, c.UnitName, qty));
        }
        return new UsageResponse(day.ToString("yyyy-MM-dd"), id, result, result.Sum(r => r.Quantity), truncated);
    }, ct);

    private static decimal ReadQty(M.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "The billing system reported a usage quantity in an unknown format.");
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    public Task<CreatedPlanDto> CreatePlan(CreatePlanRequest req, CancellationToken ct) => Budget(async t =>
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "The plan name is required.");
        if (req.Price is null || req.Price < 0 || req.Price > 10_000_000m || decimal.Round(req.Price.Value, 2) != req.Price)
            throw new BillingException(400, "The monthly price must be zero or more, with at most 2 decimals.");
        if (req.BrandId == null && string.IsNullOrWhiteSpace(req.Brand))
            throw new BillingException(400, "The plan's brand is required.");

        var brands = await _brands.ListAsync(t);
        var brand = req.BrandId != null
            ? brands.FirstOrDefault(b => b.Id == req.BrandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null) throw new BillingException(400, "The brand is not one of the shop's catalog brands.");
        if (req.BrandId != null && !string.IsNullOrWhiteSpace(req.Brand) &&
            !string.Equals(brand.Brand, req.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, "brandId and brand name do not refer to the same brand.");

        var handle = Slug(req.Name);
        if (handle.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");
        var cents = (long)(req.Price.Value * 100m);

        var family = await EnsureFamily(brand, $"brand-{brand.Id}", t);

        var claim = $"plan:{handle}";
        if (!await TryClaim(claim, t))
            throw new BillingException(409, "A plan with this name already exists or is being created.");
        try
        {
            var created = await Call<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new M.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = family.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = req.Name.Trim(),
                            Description = string.IsNullOrWhiteSpace(req.Description) ? req.Name.Trim() : req.Description.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                        }
                    }
                }, NoRetry, t),
                e => Join(e.TryGetErrorListResponse1(out var v) ? v : null),
                async () => await _client.Products.ReadProductByHandle(new M.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: CancellationToken.None));
            var p = created.Product ?? throw new BillingException(502, "The billing system returned no plan.");
            await SetClaimExternalId(claim, p.Id?.ToString() ?? "");
            return new CreatedPlanDto(p.Id ?? 0, p.Handle, p.Name, (p.PriceInCents ?? cents) / 100m, brand.Brand, brand.Id);
        }
        catch
        {
            await Release(claim); // refused: let the staff member fix and retry
            throw;
        }
    }, ct);

    private async Task<int> EnsureFamily(CatalogBrand brand, string handle, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var list = await Call(() => _client.ProductFamilies.ListProductFamilies(
                new M.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return list.Select(f => f.ProductFamily).FirstOrDefault(f => string.Equals(f?.Handle, handle, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        var existing = await Find();
        if (existing != null) return existing.Value;
        try
        {
            var created = await Call<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new M.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } }
                }, NoRetry, ct),
                e => Join(e.TryGetErrorListResponse1(out var v) ? v : null),
                async () =>
                {
                    var list = await _client.ProductFamilies.ListProductFamilies(new M.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: CancellationToken.None);
                    var f = list.FirstOrDefault(x => x.ProductFamily?.Handle == handle);
                    return f;
                });
            if (created.ProductFamily?.Id is int id) return id;
        }
        catch (BillingException) // a concurrent creator won the race: use theirs
        {
            var again = await Find();
            if (again != null) return again.Value;
            throw;
        }
        throw new BillingException(502, "The billing system returned no product family.");
    }

    public Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct) => Budget(async t =>
    {
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (currency is not { Length: 3 } || !currency.All(char.IsAsciiLetter)) throw new BillingException(400, "The currency must be a 3-letter code.");
        if (req.Price is null || req.Price <= 0 || decimal.Round(req.Price.Value, 2) != req.Price)
            throw new BillingException(400, "The price must be greater than zero, with at most 2 decimals.");

        var product = (await Call(() => _client.Products.ReadProduct(new M.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t))).Product
            ?? throw new BillingException(404, "Plan not found.");
        if (product.ArchivedAt != null) throw new BillingException(409, "The plan is archived.");
        var ppId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the site's primary currency; the plan's own price is in it.");
        if (site?.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not a currency enabled on the billing site.");

        async Task<ProductPricePoint> ReadPp() => (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(
            new M.Requests.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = M.Models.AnyOf.ProductIdModel.Int(planId),
                PricePointId = M.Models.AnyOf.PricePointIdModel.Int(ppId),
                CurrencyPrices = true,
            }, cancellationToken: t))).PricePoint ?? throw new BillingException(502, "The billing system returned no price point.");

        var pp = await ReadPp();
        if ((pp.TrialPriceInCents ?? 0) > 0 || (pp.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(422, "The plan has trial or initial charges; its currency prices cannot be managed here.");

        var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        var claim = $"ccy:{ppId}:{currency}";
        if (!await TryClaim(claim, t)) throw new BillingException(409, "This currency price is already being set.");
        try
        {
            Func<Task<CurrencyPricesResponse?>> settle = async () =>
            {
                var after = await ReadPp();
                return after.CurrencyPrices?.Any(c => c.Currency == currency) == true ? new CurrencyPricesResponse { CurrencyPrices = after.CurrencyPrices } : null;
            };
            if (existing?.Id == null)
            {
                await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new M.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Truncate(req.Price.Value), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, NoRetry, t),
                    e => Join(e.TryGetErrorArrayMapResponse1(out var v) ? v : null), settle);
                existing = (await ReadPp()).CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            }
            if (existing?.Id != null && (decimal?)existing.Price != req.Price)
            {
                await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new M.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)req.Price.Value }] }
                    }, NoRetry, t),
                    e => Join(e.TryGetErrorArrayMapResponse1(out var v) ? v : null), settle);
            }
            var stored = (await ReadPp()).CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (stored?.Price == null || (decimal)stored.Price.Value != req.Price)
                throw new BillingException(409, "The billing system did not store the requested currency price (it may price this currency from the exchange rate).");
            return new CurrencyPriceDto(planId, currency, (decimal)stored.Price.Value);
        }
        finally
        {
            await Release(claim);
        }
    }, ct);

    // ---------------------------------------------------------------- staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? dateText, CancellationToken ct) => Budget(async t =>
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "The date must be a real calendar date in YYYY-MM-DD format.");

        var s = await ReadSub(id, t);
        if (!(Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing)))
            throw new BillingException(409, $"A subscription in state '{s.State?.Value}' is not billed, so it has no next billing date to set.");
        var offset = s.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date <= today) throw new BillingException(400, "The next billing date must be in the future.");

        var target = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        await Call<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new M.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, NoRetry, t),
            e => Join(e.TryGetErrorListResponse1(out var v) ? v : null),
            () => Settled(id, x => x.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(x.CurrentPeriodEndsAt.Value.DateTime) == date));

        var after = await ReadSub(id, t);
        if (after.CurrentPeriodEndsAt == null || DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.DateTime) != date)
            throw new BillingException(502, "The billing system accepted the change but the next billing date is not the requested date.");
        return ToDto(after);
    }, ct);
}
