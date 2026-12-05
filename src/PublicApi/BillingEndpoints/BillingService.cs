using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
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

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). A shopper is a Maxio customer whose
/// reference is the JWT name claim; a plan is a Maxio product; a brand is a Maxio product family.
/// </summary>
public class BillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 100;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, IRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ error boundary

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, int refusalStatus = 422)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException ex)
        {
            throw Translate(ex, refusalStatus);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(502, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(502, "The billing system did not answer in time.");
        }
    }

    private static bool IsNotFound(Exception ex) => ex is BillingException { StatusCode: 404 };

    private static bool IsUnknownOutcome(BillingException ex) => ex.StatusCode == 502 && ex.InnerException is SdkConnectionException;

    private BillingException Translate(ApiException ex, int refusalStatus)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered HTTP {Status} for {Method}", status, ex.Method);
        if (ex is ResponseDeserializationException)
            return new BillingException(502, "The billing system answered with something unreadable.", ex);
        if (status == 404) return new BillingException(404, "Not found.", ex);
        if (status is 401 or 403) return new BillingException(502, "The billing system is not available.", ex);
        if (status == 429) return new BillingException(503, "The billing system is busy, try again later.", ex);
        if (status >= 500) return new BillingException(502, "The billing system failed to process the request.", ex);
        var reason = Describe(ex);
        return new BillingException(refusalStatus,
            string.IsNullOrWhiteSpace(reason) ? $"The billing system refused the request (HTTP {status})." : reason, ex);
    }

    private static string? ListOf(ErrorListResponse1? l) => l?.Errors is { Count: > 0 } e ? string.Join(" ", e) : null;

    private static string? Describe(ApiException ex)
    {
        try
        {
            switch (ex)
            {
                case ApiException<CreateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var a) ? ListOf(a) : null;
                case ApiException<UpdateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b) ? ListOf(b) : null;
                case ApiException<PauseSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var c) ? ListOf(c) : null;
                case ApiException<ResumeSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var d) ? ListOf(d) : null;
                case ApiException<ReactivateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var f) ? ListOf(f) : null;
                case ApiException<CreateProductError> e: return e.Error.TryGetErrorListResponse1(out var g) ? ListOf(g) : null;
                case ApiException<CreateProductFamilyError> e: return e.Error.TryGetErrorListResponse1(out var h) ? ListOf(h) : null;
                case ApiException<RawError> e: return Trim(e.Error.ReadAsString());
            }
        }
        catch (Exception)
        {
            // no reason available
        }
        return null;
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 300 ? s[..300] : s);

    // ------------------------------------------------------------------ claims

    private async Task<bool> TryClaim(string key)
    {
        var cutoff = DateTime.UtcNow - StaleClaim;
        var stale = await _db.BillingClaims.Where(c => c.Key == key && c.CreatedAtUtc < cutoff).ToListAsync();
        if (stale.Count > 0)
        {
            _db.BillingClaims.RemoveRange(stale);
            try { await _db.SaveChangesAsync(); } catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }
        try
        {
            _db.BillingClaims.Add(new BillingClaim { Key = key, CreatedAtUtc = DateTime.UtcNow });
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // the store refused the second claim (SQL: key violation; in-memory: duplicate key)
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task Release(string key)
    {
        try
        {
            var rows = await _db.BillingClaims.Where(c => c.Key == key).ToListAsync();
            _db.BillingClaims.RemoveRange(rows);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex, "Could not release billing claim {Key}", key);
        }
    }

    private static string Slug(string s)
    {
        var slug = Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? "x" : slug;
    }

    // ------------------------------------------------------------------ plans

    private async Task<List<Product>> ListAllProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var p = page;
            var items = await Call(t => _client.Products.ListProducts(new MaxioAdvancedBilling.Requests.Products.ListProductsRequest
            {
                Page = p,
                PerPage = PAGE_SIZE,
            }, cancellationToken: t), ct);
            all.AddRange(items.Select(i => i.Product).Where(x => x != null && x.ArchivedAt == null)!);
            if (items.Count < PAGE_SIZE) return all;
        }
        throw new BillingException(502, "The plan list is too large to return.");
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Brand = p.ProductFamily?.Name,
    };

    public async Task<List<PlanDto>> ListPlans(CancellationToken ct)
    {
        var products = await ListAllProducts(ct);
        return products.Select(ToPlan).ToList();
    }

    private async Task<Product> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var products = await ListAllProducts(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? throw new BillingException(404, $"There is no plan '{handle}' to subscribe to.");
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<Subscription> ReadAny(int subscriptionId, CancellationToken ct)
    {
        try
        {
            var r = await Call(t => _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: t), ct);
            return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (BillingException ex) when (IsNotFound(ex))
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    private async Task<Subscription> ReadOwned(string user, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadAny(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s, bool? paid = null) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        Paid = paid,
        NextBillingDate = s.CurrentPeriodEndsAt,
    };

    private async Task<bool> IsPaid(Subscription s, CancellationToken ct)
    {
        if ((s.BalanceInCents ?? 0) > 0) return false;
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var p = page;
            var r = await Call(t => _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                Page = p,
                PerPage = PAGE_SIZE,
            }, cancellationToken: t), ct);
            foreach (var inv in r.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (r.Invoices.Count < PAGE_SIZE) return true;
        }
        throw new BillingException(502, "The invoice list is too large to decide whether the subscription is paid.");
    }

    public async Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(user, id, ct);
        return ToDto(sub, await IsPaid(sub, ct));
    }

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired;

    public async Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlan(planHandle, ct);

        var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await EnsureCustomer(user, ct);

        var key = $"subscribe:{user}:{plan.Handle}";
        if (!await TryClaim(key))
            throw new BillingException(409, "A subscription to this plan is already being created.");
        try
        {
            var existing = await Call(t => _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: t), ct);
            var live = existing.Select(e => e.Subscription).FirstOrDefault(s => s != null && IsLive(s) &&
                string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));
            if (live != null)
                throw new BillingException(409, $"You already have subscription {live.Id} to this plan.");

            var reference = Guid.NewGuid().ToString("N");
            try
            {
                var created = await Call(t => _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: t), ct);
                var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
                return ToDto(sub, await IsPaid(sub, ct));
            }
            catch (BillingException ex) when (IsUnknownOutcome(ex))
            {
                // The write may have landed: settle by reference before answering.
                var found = await SettleSubscription(reference, ct);
                if (found != null) return ToDto(found, await IsPaid(found, ct));
                throw;
            }
        }
        finally
        {
            await Release(key);
        }
    }

    private async Task<Subscription?> SettleSubscription(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Call(t => _client.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: t), ct);
            return r.Subscription;
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(string user, CancellationToken ct)
    {
        var existing = await FindCustomer(user, ct);
        if (existing != null) return existing.Value;

        var key = $"customer:{user}";
        if (!await TryClaim(key))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                existing = await FindCustomer(user, ct);
                if (existing != null) return existing.Value;
            }
            throw new BillingException(409, "Your billing account is being set up, try again.");
        }
        try
        {
            existing = await FindCustomer(user, ct);
            if (existing != null) return existing.Value;

            var identityUser = await _users.FindByNameAsync(user);
            var email = identityUser?.Email;
            if (string.IsNullOrWhiteSpace(email)) email = $"{Slug(user)}@example.com";
            try
            {
                var created = await Call(t => _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = user, LastName = user, Email = email, Reference = user },
                        },
                    }, cancellationToken: t), ct);
                return created.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer.");
            }
            catch (BillingException ex) when (IsUnknownOutcome(ex))
            {
                var found = await FindCustomer(user, ct);
                if (found != null) return found.Value;
                throw;
            }
        }
        finally
        {
            await Release(key);
        }
    }

    private async Task<int?> FindCustomer(string user, CancellationToken ct)
    {
        try
        {
            var r = await Call(t => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t), ct);
            return r.Customer?.Id;
        }
        catch (BillingException ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ lifecycle

    private async Task<SubscriptionDto> Settled(string user, int id, Func<Subscription, bool> reached, CancellationToken ct, BillingException refusal)
    {
        var after = await ReadOwned(user, id, ct);
        if (reached(after)) return ToDto(after);
        throw refusal;
    }

    public async Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(user, id, ct);
        if (sub.State == SubscriptionState.OnHold) return ToDto(sub);
        try
        {
            var r = await Call(t => _client.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct, 409);
            return ToDto(r.Subscription ?? await ReadOwned(user, id, ct));
        }
        catch (BillingException ex) when (ex.StatusCode is 409 or 502)
        {
            return await Settled(user, id, s => s.State == SubscriptionState.OnHold, ct, ex);
        }
    }

    public async Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(user, id, ct);
        if (sub.State != SubscriptionState.OnHold)
        {
            if (IsLive(sub)) return ToDto(sub);
            throw new BillingException(409, $"The subscription is {sub.State?.Value}; only a paused subscription can be resumed.");
        }
        try
        {
            var r = await Call(t => _client.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct, 409);
            return ToDto(r.Subscription ?? await ReadOwned(user, id, ct));
        }
        catch (BillingException ex) when (ex.StatusCode is 409 or 502)
        {
            return await Settled(user, id, s => s.State != SubscriptionState.OnHold, ct, ex);
        }
    }

    public async Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(user, id, ct);
        if (sub.State == SubscriptionState.Canceled) return ToDto(sub);
        try
        {
            var r = await Call(t => _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id },
                new RequestOptions { MaxRetries = 0 }, t), ct, 409);
            return ToDto(r.Subscription ?? await ReadOwned(user, id, ct));
        }
        catch (BillingException ex) when (ex.StatusCode is 409 or 502)
        {
            return await Settled(user, id, s => s.State == SubscriptionState.Canceled, ct, ex);
        }
    }

    public async Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(user, id, ct);
        if (sub.State != SubscriptionState.Canceled) return ToDto(sub);
        try
        {
            var r = await Call(t => _client.SubscriptionStatus.ReactivateSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
                }, new RequestOptions { MaxRetries = 0 }, t), ct, 409);
            return ToDto(r.Subscription ?? await ReadOwned(user, id, ct));
        }
        catch (BillingException ex) when (ex.StatusCode is 409 or 502)
        {
            return await Settled(user, id, s => s.State != SubscriptionState.Canceled, ct, ex);
        }
    }

    public async Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct)
    {
        var sub = await ReadOwned(user, id, ct);
        var plan = await RequirePlan(planHandle, ct);
        bool OnPlan(Subscription s) => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
        if (OnPlan(sub)) return ToDto(sub);
        try
        {
            await Call(t => _client.Subscriptions.UpdateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                }, cancellationToken: t), ct, 409);
        }
        catch (BillingException ex) when (ex.StatusCode is 409 or 502)
        {
            return await Settled(user, id, OnPlan, ct, ex);
        }
        return await Settled(user, id, OnPlan, ct,
            new BillingException(502, "The billing system did not move the subscription to the new plan."));
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageResponse> Usage(string user, int id, string? dateText, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dateText) ||
            !DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date written YYYY-MM-DD.");

        await ReadOwned(user, id, ct);

        var comps = await Call(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);

        var result = new UsageResponse { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var c in comps.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = c!.ComponentId!.Value;
            var capped = true;
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var p = page;
                var usages = await Call(t => _client.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = PAGE_SIZE,
                    }, cancellationToken: t), ct);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u?.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    string? qty = null;
                    if (u.Quantity != null)
                    {
                        if (u.Quantity.TryGetString(out var qs)) qty = qs;
                        else if (u.Quantity.TryGetInt(out var qi)) qty = qi.ToString(CultureInfo.InvariantCulture);
                    }
                    result.Usages.Add(new UsageDto
                    {
                        Id = u.Id,
                        ComponentId = componentId,
                        ComponentHandle = c.ComponentHandle,
                        ComponentName = c.Name,
                        Quantity = qty,
                        Memo = u.Memo,
                        RecordedAt = u.CreatedAt,
                    });
                }
                if (usages.Count < PAGE_SIZE) { capped = false; break; }
            }
            if (capped) throw new BillingException(502, "The usage result is too large to return.");
        }
        return result;
    }

    // ------------------------------------------------------------------ staff

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is null or <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = request.MonthlyPrice.Value * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "monthlyPrice cannot have more than two decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");

        var brand = (await _brands.ListAsync(ct)).FirstOrDefault(b =>
            string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null) throw new BillingException(400, $"'{request.Brand}' is not a brand of the catalog.");

        var name = request.Name.Trim();
        var familyId = await EnsureFamily(brand.Brand, ct);

        var key = $"plan:{Slug(brand.Brand)}:{Slug(name)}";
        if (!await TryClaim(key)) throw new BillingException(409, "This plan is already being added.");
        try
        {
            var existing = await ListAllProducts(ct);
            if (existing.Any(p => p.ProductFamily?.Id == familyId && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new BillingException(409, $"The brand '{brand.Brand}' already has a plan named '{name}'.");

            var handle = $"{Slug(name)}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
            Product? product;
            try
            {
                product = (await Call(t => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = name,
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                        },
                    },
                }, cancellationToken: t), ct)).Product;
            }
            catch (BillingException ex) when (IsUnknownOutcome(ex))
            {
                try
                {
                    product = (await Call(t => _client.Products.ReadProductByHandle(
                        new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t), ct)).Product;
                }
                catch (BillingException) { throw ex; }
            }
            if (product == null) throw new BillingException(502, "The billing system returned no plan.");
            return ToPlan(product);
        }
        finally
        {
            await Release(key);
        }
    }

    private async Task<int> EnsureFamily(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await Call(t => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t), ct);
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var found = await Find();
        if (found != null) return found.Value;

        var key = $"family:{Slug(brand)}";
        if (!await TryClaim(key))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                found = await Find();
                if (found != null) return found.Value;
            }
            throw new BillingException(409, "The brand is being set up, try again.");
        }
        try
        {
            found = await Find();
            if (found != null) return found.Value;
            try
            {
                var created = await Call(t => _client.ProductFamilies.CreateProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand, Handle = Slug(brand) } },
                    }, cancellationToken: t), ct);
                return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no brand.");
            }
            catch (BillingException ex) when (IsUnknownOutcome(ex))
            {
                found = await Find();
                if (found != null) return found.Value;
                throw;
            }
        }
        finally
        {
            await Release(key);
        }
    }

    public async Task<PlanDto> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Currency) || !Regex.IsMatch(request.Currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter code.");
        if (request.Price is null or <= 0) throw new BillingException(400, "price must be greater than zero.");
        var currency = request.Currency.Trim().ToUpperInvariant();
        var price = request.Price.Value;

        Product? product;
        try
        {
            product = (await Call(t => _client.Products.ReadProduct(
                new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product;
        }
        catch (BillingException ex) when (IsNotFound(ex))
        {
            throw new BillingException(404, "Plan not found.");
        }
        if (product?.DefaultProductPricePointId == null) throw new BillingException(404, "Plan not found.");
        var pricePointId = product.DefaultProductPricePointId.Value;

        var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        if (site?.NonPrimaryCurrencies?.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)) != true)
        {
            var allowed = site?.NonPrimaryCurrencies is { Count: > 0 } l ? string.Join(", ", l) : "none";
            throw new BillingException(422, $"The shop does not define the currency {currency}. Defined other currencies: {allowed}.");
        }

        async Task<IReadOnlyList<CurrencyPrice>> Read()
        {
            var pp = await Call(t => _client.ProductPricePoints.ReadProductPricePoint(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: t), ct);
            return pp.PricePoint?.CurrencyPrices ?? new List<CurrencyPrice>();
        }

        CurrencyPrice? Pick(IReadOnlyList<CurrencyPrice> l) =>
            l.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        var key = $"currency:{planId}:{currency}";
        if (!await TryClaim(key)) throw new BillingException(409, "This currency price is already being set.");
        try
        {
            var existing = Pick(await Read());
            try
            {
                if (existing?.Id == null)
                {
                    await Call(t => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<CreateProductCurrencyPrice>
                                {
                                    new() { Currency = currency, Price = (int)Math.Round(price, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline },
                                },
                            },
                        }, cancellationToken: t), ct);
                    existing = Pick(await Read());
                }
                if (existing?.Id != null && (decimal?)existing.Price != price)
                {
                    var cpId = existing.Id.Value;
                    await Call(t => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = cpId, Price = (double)price } },
                            },
                        }, cancellationToken: t), ct);
                }
            }
            catch (BillingException ex) when (IsUnknownOutcome(ex))
            {
                // outcome unknown: the read below settles it
            }

            var all = await Read();
            var after = Pick(all);
            if (after?.Price == null || (decimal)after.Price.Value != price)
                throw new BillingException(502, $"The billing system did not store the {currency} price (it holds {after?.Price?.ToString(CultureInfo.InvariantCulture) ?? "none"}).");

            var dto = ToPlan(product);
            dto.CurrencyPrices = all.Where(c => c.Currency != null && c.Price != null)
                .Select(c => new CurrencyPriceDto { Currency = c.Currency!, Price = (decimal)c.Price!.Value }).ToList();
            return dto;
        }
        finally
        {
            await Release(key);
        }
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? dateText, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dateText) ||
            !DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date written YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "date must be in the future.");

        var sub = await ReadAny(id, ct);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired || sub.State == SubscriptionState.OnHold ||
            sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.Suspended)
            throw new BillingException(409, $"A {sub.State?.Value} subscription is not billed on a set date.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var next = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        try
        {
            await Call(t => _client.Subscriptions.UpdateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = next } },
                }, cancellationToken: t), ct, 409);
        }
        catch (BillingException ex) when (IsUnknownOutcome(ex))
        {
            // outcome unknown: the re-read below settles it
        }
        var after = await ReadAny(id, ct);
        if (after.CurrentPeriodEndsAt == null || DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.DateTime) != day)
            throw new BillingException(502, "The billing system did not move the next billing date.");
        return ToDto(after);
    }
}
