using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using G = Microsoft.eShopWeb.PublicApi.Maxio.MaxioGateway;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>All Maxio-backed subscription behaviour. Maxio is the system of record; nothing here is stubbed.</summary>
public class MaxioBillingService
{
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private const string FamilyPrefix = "brand-";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        CatalogContext db, UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _brands = brands;
        _db = db;
        _users = users;
        _log = log;
    }

    public static string CallerName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } n
            ? n
            : throw new MaxioException(401, "The token carries no user name.");

    private static string Reason(ErrorListResponse1? l) => G.Reasons(l);

    // ------------------------------------------------------------------ 1. plans

    public async Task<ListPlansResponse> ListPlans(CancellationToken ct)
    {
        var result = new ListPlansResponse();
        foreach (var brand in await _brands.ListAsync(ct))
        {
            var handle = $"handle:{FamilyPrefix}{brand.Id}";
            for (int page = 1; ; page++)
            {
                if (page > MaxPages) { result.Truncated = true; break; }
                IReadOnlyList<ProductResponse> products;
                try
                {
                    products = await G.Typed<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                        t => _client.ProductFamilies.ListProductsForProductFamily(
                            new ListProductsForProductFamilyRequest { ProductFamilyId = handle, Page = page, PerPage = PerPage },
                            G.Read, t),
                        e => e.TryGetString(out var s) ? s : G.RawReason(e), ct, _log);
                }
                catch (MaxioException ex) when (ex.StatusCode == 404) { break; } // brand has no family yet
                foreach (var pr in products.Select(p => p.Product))
                {
                    if (pr?.Id is null || pr.Handle is null || pr.ArchivedAt is not null) continue;
                    result.Plans.Add(new PlanDto(pr.Id.Value, pr.Handle, pr.Name ?? pr.Handle,
                        (pr.PriceInCents ?? 0) / 100m, brand.Id, brand.Brand));
                }
                if (products.Count < PerPage) break;
            }
        }
        return result;
    }

    /// <summary>Subscribe/switch may only use a handle the plans listing returns; a partial listing cannot validate.</summary>
    private async Task<PlanDto> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new MaxioException(400, "planHandle is required.");
        var plans = await ListPlans(ct);
        var plan = plans.Plans.FirstOrDefault(p => p.Handle == handle);
        if (plan is null && plans.Truncated)
            throw new MaxioException(503, "The plan list is incomplete; try again later.");
        return plan ?? throw new MaxioException(404, $"Plan '{handle}' is not offered.");
    }

    // ------------------------------------------------------------------ guards

    /// <summary>Reads the subscription and refuses (404) unless it belongs to the caller.</summary>
    private async Task<Subscription> Owned(ClaimsPrincipal user, int subscriptionId, CancellationToken ct)
    {
        var name = CallerName(user);
        var sub = await ReadSub(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, name, StringComparison.Ordinal))
            throw new MaxioException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await G.Raw(t => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, G.Read, t), ct, _log);
        return r.Subscription ?? throw new MaxioException(502, "Billing provider returned no subscription.");
    }

    // ------------------------------------------------------------------ 2. subscribe

    public async Task<SubscriptionDto> Subscribe(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        var name = CallerName(user);
        var plan = await RequireOfferedPlan(planHandle, ct);
        var site = await G.Raw(t => _client.Sites.ReadSite(G.Read, t), ct, _log);
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var key = $"subscribe:{name}:{plan.Handle}";
        var reference = $"{key}#{Guid.NewGuid():N}";
        await TakeClaim(key, reference, "You are already subscribed to this plan.", async existing =>
        {
            if (existing.Status == MaxioOperationClaim.Pending) return false; // in flight
            if (existing.Status == MaxioOperationClaim.Unknown && existing.ResultRef is { } rf)
            {
                var found = await FindByReference(rf, ct);
                if (found is null) return true; // the earlier write never landed
                existing.Status = MaxioOperationClaim.Done;
                existing.ResultRef = found.Id?.ToString(CultureInfo.InvariantCulture);
                await _db.SaveChangesAsync(ct);
            }
            if (int.TryParse(existing.ResultRef, out var subId))
            {
                var s = await ReadSub(subId, ct);
                return s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired;
            }
            return false;
        }, ct);

        try
        {
            var customerId = await EnsureCustomer(name, ct);
            Subscription created;
            try
            {
                var resp = await G.Typed<SubscriptionResponse, CreateSubscriptionError>(
                    t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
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
                    }, G.Write, t),
                    e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : G.RawReason(e), ct, _log);
                created = resp.Subscription ?? throw new MaxioException(502, "Billing provider returned no subscription.");
            }
            catch (MaxioException ex) when (G.IsUnknownOutcome(ex))
            {
                // The write may have landed: settle by the reference we sent.
                var found = await FindByReferenceSafe(reference, ct);
                if (found is null)
                {
                    await SetClaim(key, MaxioOperationClaim.Unknown, reference, ct);
                    throw new MaxioException(409, "The outcome of the subscription request is unknown; retry shortly to settle it.", ex);
                }
                created = found;
            }
            await SetClaim(key, MaxioOperationClaim.Done, created.Id?.ToString(CultureInfo.InvariantCulture), ct);
            return await ToDto(created, ct);
        }
        catch (MaxioException ex)
        {
            if (!G.IsUnknownOutcome(ex)) await ReleaseClaim(key, ct); // Maxio refused the call: release the claim
            throw;
        }
    }

    private async Task<Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await G.Typed<SubscriptionResponse, FindSubscriptionError>(
                t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, G.Read, t),
                e => G.RawReason(e), ct, _log);
            return r.Subscription;
        }
        catch (MaxioException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<Subscription?> FindByReferenceSafe(string reference, CancellationToken ct)
    {
        try { return await FindByReference(reference, ct); }
        catch (MaxioException) { return null; }
    }

    private async Task<int> EnsureCustomer(string name, CancellationToken ct)
    {
        var existing = await FindCustomer(name, ct);
        if (existing is not null) return existing.Value;

        var appUser = await _users.FindByNameAsync(name);
        var email = appUser?.Email ?? (name.Contains('@') ? name : null);
        if (string.IsNullOrWhiteSpace(email))
            throw new MaxioException(422, "The signed-in user has no email address to bill.");
        var local = email.Split('@')[0];
        try
        {
            var created = await G.Typed<CustomerResponse, CreateCustomerError>(
                t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = name }
                    }
                }, G.Write, t),
                e => G.RawReason(e), ct, _log);
            return created.Customer.Id ?? throw new MaxioException(502, "Billing provider returned no customer id.");
        }
        catch (MaxioException)
        {
            // duplicate (422) or unknown outcome: the customer may exist now; reuse it when it does
            var again = await FindCustomerSafe(name, ct);
            if (again is not null) return again.Value;
            throw;
        }
    }

    private async Task<int?> FindCustomerSafe(string reference, CancellationToken ct)
    {
        try { return await FindCustomer(reference, ct); } catch (MaxioException) { return null; }
    }

    private async Task<int?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await G.Raw(t => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, G.Read, t), ct, _log);
            return r.Customer.Id;
        }
        catch (MaxioException ex) when (ex.StatusCode == 404) { return null; }
    }

    // ------------------------------------------------------------------ 3. read + paid

    public async Task<SubscriptionDto> Get(ClaimsPrincipal user, int id, CancellationToken ct) =>
        await ToDto(await Owned(user, id, ct), ct);

    private async Task<SubscriptionDto> ToDto(Subscription sub, CancellationToken ct)
    {
        var balance = Math.Max((sub.BalanceInCents ?? 0) / 100m, 0m);
        var openDue = await OpenInvoicesDue(sub.Id!.Value, ct);
        return new SubscriptionDto
        {
            SubscriptionId = sub.Id!.Value,
            State = sub.State?.ToString(),
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            Paid = balance <= 0m && openDue <= 0m,
            BalanceDue = Math.Max(balance, openDue),
            CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
            CanceledAt = sub.CanceledAt,
        };
    }

    private async Task<decimal> OpenInvoicesDue(int subscriptionId, CancellationToken ct)
    {
        decimal total = 0m;
        for (int page = 1; ; page++)
        {
            if (page > MaxPages) throw new MaxioException(503, "Cannot determine what is owed right now; try again later.");
            var r = await G.Raw(t => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = subscriptionId, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage
            }, G.Read, t), ct, _log);
            foreach (var inv in r.Invoices)
            {
                if (inv.SubscriptionId is int sid && sid != subscriptionId) continue;
                if (!decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
                    throw new MaxioException(502, "Billing provider returned an unreadable invoice amount.");
                if (d > 0) total += d;
            }
            if (r.Invoices.Count < PerPage) break;
        }
        return total;
    }

    // ------------------------------------------------------------------ 4/5. pause, resume, cancel, restart

    public Task<SubscriptionDto> Pause(ClaimsPrincipal user, int id, CancellationToken ct) =>
        StateChange<PauseSubscriptionError>(user, id, new[] { SubscriptionState.OnHold }, ct,
            t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, G.Write, t),
            e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : G.RawReason(e));

    public Task<SubscriptionDto> Resume(ClaimsPrincipal user, int id, CancellationToken ct) =>
        StateChange<ResumeSubscriptionError>(user, id, new[] { SubscriptionState.Active, SubscriptionState.Trialing }, ct,
            t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, G.Write, t),
            e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : G.RawReason(e));

    public Task<SubscriptionDto> Cancel(ClaimsPrincipal user, int id, CancellationToken ct) =>
        StateChange<CancelSubscriptionError>(user, id, new[] { SubscriptionState.Canceled }, ct,
            t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() },
            }, G.Write, t),
            e => G.RawReason(e));

    public Task<SubscriptionDto> Restart(ClaimsPrincipal user, int id, CancellationToken ct) =>
        StateChange<ReactivateSubscriptionError>(user, id, new[] { SubscriptionState.Active, SubscriptionState.Trialing }, ct,
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
            }, G.Write, t),
            e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : G.RawReason(e));

    private async Task<SubscriptionDto> StateChange<TError>(ClaimsPrincipal user, int id, SubscriptionState[] expected,
        CancellationToken ct, Func<CancellationToken, Task<SubscriptionResponse>> call, Func<TError, string> reason)
        where TError : ApiError
    {
        await Owned(user, id, ct);
        Subscription result;
        try
        {
            var r = await G.Typed(call, reason, ct, _log);
            result = r.Subscription ?? throw new MaxioException(502, "Billing provider returned no subscription.");
        }
        catch (MaxioException ex) when (G.IsUnknownOutcome(ex))
        {
            var again = await ReadSub(id, ct);
            if (!expected.Any(s => again.State == s))
                throw new MaxioException(409, "The outcome is unknown; check the subscription state before retrying.", ex);
            result = again;
        }
        return await ToDto(result, ct);
    }

    // ------------------------------------------------------------------ 6. switch

    public async Task<SubscriptionDto> Switch(ClaimsPrincipal user, int id, string? handle, CancellationToken ct)
    {
        var sub = await Owned(user, id, ct);
        var plan = await RequireOfferedPlan(handle, ct);
        bool ended = sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Unpaid
                     || sub.State == SubscriptionState.TrialEnded;
        bool live = sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing;
        if (!ended && !live)
            throw new MaxioException(409, $"A subscription in state '{sub.State}' cannot be switched; resume it first.");
        if (live && sub.Product?.Handle == plan.Handle)
            throw new MaxioException(409, "The subscription is already on that plan.");

        var key = $"switch:{id}";
        await TakeClaim(key, "switch", "A switch is already in progress for this subscription.",
            existing => Task.FromResult(DateTimeOffset.UtcNow - existing.CreatedAt > TimeSpan.FromMinutes(5)), ct);
        try
        {
            bool reactivated = false;
            if (ended)
            {
                await Landed(() => G.Typed<SubscriptionResponse, ReactivateSubscriptionError>(
                    t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                    { SubscriptionId = id, Body = new ReactivateSubscriptionRequest() }, G.Write, t),
                    e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : G.RawReason(e), ct, _log), id, ct,
                    s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing);
                reactivated = true;
            }
            if (sub.Product?.Handle != plan.Handle || !reactivated)
            {
                try
                {
                    await Landed(() => G.Typed<SubscriptionResponse, MigrateSubscriptionProductError>(
                        t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                { ProductHandle = plan.Handle, PreservePeriod = !reactivated }
                            }
                        }, G.Write, t),
                        e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : G.RawReason(e), ct, _log), id, ct,
                        s => s.Product?.Handle == plan.Handle);
                }
                catch (MaxioException) when (reactivated)
                {
                    // do not leave a subscription the shopper had cancelled running
                    try
                    {
                        await G.Typed<SubscriptionResponse, CancelSubscriptionError>(
                            t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                            { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } }, G.Write, t),
                            e => G.RawReason(e), ct, _log);
                    }
                    catch (MaxioException inner) { _log.LogError(inner, "Could not re-cancel subscription {Id} after a failed switch", id); }
                    throw;
                }
            }
            return await ToDto(await ReadSub(id, ct), ct);
        }
        finally
        {
            await ReleaseClaim(key, CancellationToken.None);
        }
    }

    /// <summary>Runs a write; on an unknown outcome re-reads the subscription and accepts it if the effect is visible.</summary>
    private async Task Landed(Func<Task<SubscriptionResponse>> write, int id, CancellationToken ct, Func<Subscription, bool> landed)
    {
        try { await write(); }
        catch (MaxioException ex) when (G.IsUnknownOutcome(ex))
        {
            var again = await ReadSub(id, ct);
            if (!landed(again))
                throw new MaxioException(409, "The outcome is unknown; check the subscription before retrying.", ex);
        }
    }

    // ------------------------------------------------------------------ 7. usage

    public async Task<UsageResponse> Usage(ClaimsPrincipal user, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioException(400, "date must be a real calendar date formatted YYYY-MM-DD.");
        await Owned(user, id, ct);

        var comps = await G.Raw(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, G.Read, t), ct, _log);
        var result = new UsageResponse { SubscriptionId = id, Date = date! };
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var c in comps.Select(x => x.Component).Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = c!.ComponentId!.Value;
            var dto = new UsageComponentDto { ComponentId = componentId, Name = c.Name };
            for (int page = 1; ; page++)
            {
                if (page > MaxPages) { result.Truncated = true; break; }
                var list = await G.Raw(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since, UntilDate = until, Page = page, PerPage = PerPage,
                }, G.Read, t), ct, _log);
                foreach (var u in list.Select(x => x.Usage))
                {
                    if (u is null) continue;
                    if (u.CreatedAt is { } created && DateOnly.FromDateTime(created.DateTime) != day) continue;
                    var q = ReadQuantity(u.Quantity);
                    dto.Quantity += q;
                    dto.Entries.Add(new UsageEntryDto(u.Id, q, u.CreatedAt, u.Memo));
                }
                if (list.Count < PerPage) break;
            }
            result.Components.Add(dto);
        }
        return result;
    }

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q is null) return 0m;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new MaxioException(502, "Billing provider returned an unreadable usage quantity.");
    }

    // ------------------------------------------------------------------ 8. new plan

    public async Task<PlanDto> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new MaxioException(400, "name is required.");
        if (req.MonthlyPrice is null || req.MonthlyPrice < 0 || decimal.Round(req.MonthlyPrice.Value, 2) != req.MonthlyPrice)
            throw new MaxioException(400, "monthlyPrice must be a non-negative amount with at most 2 decimals.");
        if (req.CatalogBrandId is null) throw new MaxioException(400, "catalogBrandId is required.");
        var brand = await _brands.GetByIdAsync(req.CatalogBrandId.Value, ct)
                    ?? throw new MaxioException(422, $"Brand {req.CatalogBrandId} is not in the shop catalog.");

        var familyHandle = $"{FamilyPrefix}{brand.Id}";
        await EnsureFamily(familyHandle, brand.Brand, ct);

        var name = req.Name.Trim();
        var key = $"plan:{brand.Id}:{name.ToLowerInvariant()}";
        await TakeClaim(key, "plan", "A plan with that name already exists for this brand.", _ => Task.FromResult(false), ct);
        try
        {
            Product product;
            try
            {
                var r = await G.Typed<ProductResponse, CreateProductError>(
                    t => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = $"handle:{familyHandle}",
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name,
                                Handle = Slug($"plan-{brand.Id}-{name}"),
                                Description = name,
                                PriceInCents = (long)(req.MonthlyPrice.Value * 100m),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            }
                        }
                    }, G.Write, t),
                    e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : G.RawReason(e), ct, _log);
                product = r.Product;
            }
            catch (MaxioException ex) when (G.IsUnknownOutcome(ex))
            {
                var found = (await ListPlans(ct)).Plans.FirstOrDefault(p => p.BrandId == brand.Id && p.Name == name);
                if (found is null)
                {
                    await SetClaim(key, MaxioOperationClaim.Unknown, null, ct);
                    throw new MaxioException(409, "The outcome of the plan creation is unknown; list plans to check.", ex);
                }
                await SetClaim(key, MaxioOperationClaim.Done, found.PlanId.ToString(CultureInfo.InvariantCulture), ct);
                return found;
            }
            await SetClaim(key, MaxioOperationClaim.Done, product.Id?.ToString(CultureInfo.InvariantCulture), ct);
            return new PlanDto(product.Id ?? 0, product.Handle ?? string.Empty, product.Name ?? name,
                (product.PriceInCents ?? 0) / 100m, brand.Id, brand.Brand);
        }
        catch (MaxioException ex)
        {
            if (!G.IsUnknownOutcome(ex) && ex.StatusCode != 409) await ReleaseClaim(key, ct);
            throw;
        }
    }

    /// <summary>Maxio only gives a product a handle when we send one; subscribers choose a plan by handle.</summary>
    private static string Slug(string text)
    {
        var chars = text.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        var slug = System.Text.RegularExpressions.Regex.Replace(new string(chars), "-+", "-").Trim('-');
        return slug.Length > 80 ? slug[..80].TrimEnd('-') : slug;
    }

    private async Task EnsureFamily(string handle, string name, CancellationToken ct)
    {
        var fams = await G.Raw(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), G.Read, t), ct, _log);
        if (fams.Any(f => f.ProductFamily?.Handle == handle)) return;
        try
        {
            await G.Typed<ProductFamilyResponse, CreateProductFamilyError>(
                t => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } }
                }, G.Write, t),
                e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : G.RawReason(e), ct, _log);
        }
        catch (MaxioException)
        {
            // duplicate or unknown outcome: re-read; if the family exists now, carry on
            var again = await G.Raw(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), G.Read, t), ct, _log);
            if (!again.Any(f => f.ProductFamily?.Handle == handle)) throw;
        }
    }

    // ------------------------------------------------------------------ 9. currency price

    public async Task<IReadOnlyList<CurrencyPriceDto>> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Currency) || req.Currency.Trim().Length != 3 || !req.Currency.Trim().All(char.IsLetter))
            throw new MaxioException(400, "currency must be a 3-letter code.");
        if (req.Price is null || req.Price <= 0 || decimal.Truncate(req.Price.Value) != req.Price)
            throw new MaxioException(400, "price must be a positive whole number of currency units (Maxio takes an integer here).");
        var currency = req.Currency.Trim().ToUpperInvariant();

        var product = await G.Raw(t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, G.Read, t), ct, _log);
        var familyHandle = product.Product.ProductFamily?.Handle;
        if (familyHandle is null || !familyHandle.StartsWith(FamilyPrefix, StringComparison.Ordinal)
            || !int.TryParse(familyHandle[FamilyPrefix.Length..], out var brandId)
            || await _brands.GetByIdAsync(brandId, ct) is null || product.Product.ArchivedAt is not null)
            throw new MaxioException(404, "Plan not found.");
        var pricePointId = product.Product.DefaultProductPricePointId
                           ?? throw new MaxioException(422, "The plan has no default price point.");

        var key = $"currency:{pricePointId}:{currency}";
        await TakeClaim(key, "currency", $"A {currency} price for this plan already exists.", _ => Task.FromResult(false), ct);
        try
        {
            CurrencyPricesResponse r;
            try
            {
                r = await G.Typed<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    t => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new() { Currency = currency, Price = (int)req.Price.Value, Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, G.Write, t),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? "Maxio rejected the currency price: " + string.Join("; ", (m.Errors ?? new Dictionary<string, System.Text.Json.JsonElement>()).Select(kv => kv.Key + " " + kv.Value)) : G.RawReason(e), ct, _log);
            }
            catch (MaxioException ex) when (G.IsUnknownOutcome(ex))
            {
                var pp = await G.Raw(t => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId), PricePointId = PricePointIdModel.Int(pricePointId), CurrencyPrices = true
                }, G.Read, t), ct, _log);
                var landed = pp.PricePoint?.CurrencyPrices?.Where(c => c.Currency == currency).ToList();
                if (landed is not { Count: > 0 })
                {
                    await SetClaim(key, MaxioOperationClaim.Unknown, null, ct);
                    throw new MaxioException(409, "The outcome of the currency price is unknown; retry shortly.", ex);
                }
                await SetClaim(key, MaxioOperationClaim.Done, null, ct);
                return landed.Select(c => new CurrencyPriceDto(c.Currency, c.Price, c.FormattedPrice)).ToList();
            }
            await SetClaim(key, MaxioOperationClaim.Done, null, ct);
            return r.CurrencyPrices.Select(c => new CurrencyPriceDto(c.Currency, c.Price, c.FormattedPrice)).ToList();
        }
        catch (MaxioException ex)
        {
            if (!G.IsUnknownOutcome(ex) && ex.StatusCode != 409) await ReleaseClaim(key, ct);
            throw;
        }
    }

    // ------------------------------------------------------------------ 10. next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioException(400, "date must be a real calendar date formatted YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new MaxioException(400, "date must be in the future.");
        var sub = await ReadSub(id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new MaxioException(409, $"A subscription in state '{sub.State}' is not billed, so a billing date cannot be set.");

        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        try
        {
            await G.Typed<SubscriptionResponse, UpdateSubscriptionError>(
                t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, G.Write, t),
                e => e.TryGetErrorListResponse1(out var l) ? Reason(l) : G.RawReason(e), ct, _log);
        }
        catch (MaxioException ex) when (G.IsUnknownOutcome(ex)) { /* unknown outcome: verified below by re-reading */ }

        var after = await ReadSub(id, ct);
        if (after.CurrentPeriodEndsAt is not { } ends || DateOnly.FromDateTime(ends.DateTime) != day)
            throw new MaxioException(409, "Maxio did not apply the date as requested.");
        return await ToDto(after, ct);
    }

    // ------------------------------------------------------------------ claims

    /// <summary>
    /// Insert-or-fail claim: the primary key refuses a second caller. <paramref name="stale"/> decides whether an
    /// existing claim may be replaced (e.g. its subscription has ended).
    /// </summary>
    private async Task TakeClaim(string key, string resultRef, string doneMessage,
        Func<MaxioOperationClaim, Task<bool>> stale, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            _db.MaxioOperationClaims.Add(new MaxioOperationClaim { Key = key, ResultRef = resultRef });
            try
            {
                await _db.SaveChangesAsync(ct);
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException) // key refused (the in-memory store raises ArgumentException)
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.MaxioOperationClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing is null) continue; // released in between
                if (attempt == 0 && await stale(existing))
                {
                    _db.ChangeTracker.Clear();
                    await ReleaseClaim(key, ct);
                    continue;
                }
                throw new MaxioException(409, existing.Status == MaxioOperationClaim.Done
                    ? doneMessage
                    : "The same request is already in progress or its outcome is still being verified.");
            }
        }
    }

    private async Task SetClaim(string key, string status, string? resultRef, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var c = await _db.MaxioOperationClaims.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (c is null) return;
        c.Status = status;
        if (resultRef is not null) c.ResultRef = resultRef;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ReleaseClaim(string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var c = await _db.MaxioOperationClaims.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (c is null) return;
        _db.MaxioOperationClaims.Remove(c);
        await _db.SaveChangesAsync(ct);
    }
}
