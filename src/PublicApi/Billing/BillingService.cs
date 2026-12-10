using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using ApiModels = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio. Maxio is the system of record: nothing is stored locally
/// except the in-process claims that stop a double-submitted write.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 500;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private static readonly ConcurrentDictionary<string, byte> Claims = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users,
        IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _users = users;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ errors

    private static string? Json(object? o) => o is null ? null : System.Text.Json.JsonSerializer.Serialize(o);

    private static string? Lst(ErrorListResponse1? l) => l is null ? null : string.Join("; ", l.Errors);

    private static string? Detail<TErr>(Exception ex, Func<TErr, string?> get) where TErr : ApiError =>
        ex is ApiException<TErr> t ? get(t.Error) : null;

    private static string? ListDetail<TErr>(Exception ex, Func<TErr, ErrorListResponse1?> get) where TErr : ApiError =>
        ex is ApiException<TErr> t ? Lst(get(t.Error)) : null;

    private BillingException Translate(Exception ex, Func<Exception, string?>? detail, bool write)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var reason = detail?.Invoke(ex);
                if (ex is ApiException<RawError> raw && reason is null)
                {
                    var body = raw.Error.ReadAsString();
                    reason = string.IsNullOrWhiteSpace(body) ? null : (body.Length > 300 ? body[..300] : body);
                }
                _logger.LogWarning("Maxio answered {Status}: {Reason}", status, reason);
                if (ex is ResponseDeserializationException)
                    return new BillingException(502, "Maxio returned a response that could not be processed.", ex,
                        write && status is >= 200 and < 300);
                if (status == 404) return new BillingException(404, reason ?? "Not found in Maxio.", ex);
                if (status is 400 or 409 or 422)
                    return new BillingException(status == 400 ? 422 : status, reason ?? "Maxio refused the request.", ex);
                if (status is 401 or 403 or 429)
                    return new BillingException(502, "Billing provider unavailable.", ex);
                return new BillingException(502, "Billing provider error (HTTP " + status + ").", ex);
            case SdkTimeoutException:
                return new BillingException(504, "Billing provider did not answer in time.", ex, write);
            case SdkConnectionException:
                return new BillingException(502, "Billing provider unreachable.", ex, write);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or were refused");
                return new BillingException(502, "Billing provider unavailable.", ex);
            default:
                return new BillingException(502, "Billing provider failure.", ex);
        }
    }

    private async Task<T> Run<T>(Func<Task<T>> call, Func<Exception, string?>? detail = null, bool write = false)
    {
        try
        {
            return await call();
        }
        catch (SdkException ex)
        {
            throw Translate(ex, detail, write);
        }
    }

    private static CancellationTokenSource WithBudget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static IDisposable Claim(string key)
    {
        if (!Claims.TryAdd(key, 0))
            throw new BillingException(409, "The same request is already in progress.");
        return new Release(key);
    }

    private sealed class Release(string key) : IDisposable
    {
        public void Dispose() => Claims.TryRemove(key, out _);
    }

    // ------------------------------------------------------------------ identity

    private async Task<ApplicationUser> UserOf(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        return user ?? throw new BillingException(401, "Unknown user.");
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;

    private async Task<int?> FindCustomerId(ApplicationUser user, CancellationToken ct)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = CustomerReference(user) }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, null, false);
        }
    }

    private async Task<int> EnsureCustomerId(ApplicationUser user, CancellationToken ct)
    {
        var id = await FindCustomerId(user, ct);
        if (id is not null) return id.Value;
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(422, "Your account has no email address, so a billing customer cannot be created.");
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = user.UserName ?? "shopper",
                        LastName = "-",
                        Email = user.Email,
                        Reference = CustomerReference(user)
                    }
                }
            }, cancellationToken: ct);
            return created.Customer.Id ?? throw new BillingException(502, "Maxio returned a customer without an id.");
        }
        catch (SdkException ex)
        {
            // Another request (or a lost response) may already have created it.
            var again = await FindCustomerId(user, ct);
            if (again is not null) return again.Value;
            throw Translate(ex, e => Detail<CreateCustomerError>(e,
                c => c.TryGetCustomerErrorResponse1(out var x) ? Json(x.Errors) : null), true);
        }
    }

    /// <summary>Reads the subscription and makes sure it belongs to the caller; unknown and foreign ids look the same.</summary>
    private async Task<Subscription> Owned(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var user = await UserOf(principal);
        var customerId = await FindCustomerId(user, ct);
        Subscription sub;
        try
        {
            sub = await ReadSub(subscriptionId, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (customerId is null || sub.Customer?.Id != customerId)
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Run(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    // ------------------------------------------------------------------ plans

    private static PlanDto ToPlan(Product p) => new(p.Id ?? 0, p.Handle, p.Name, p.Description, p.PriceInCents,
        p.Interval, p.IntervalUnit?.ToString(), p.ProductFamily?.Name, p.ProductFamily?.Handle,
        p.RequireCreditCard == true);

    private async Task<List<Product>> AllProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await Run(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: ct));
            if (batch.Count == 0) return all.Where(x => x.ArchivedAt is null).ToList();
            all.AddRange(batch.Select(b => b.Product));
        }
        throw new BillingException(502, "Plan list truncated.");
    }

    public async Task<List<PlanDto>> ListPlans(CancellationToken ct)
    {
        using var cts = WithBudget(ct);
        return (await AllProducts(cts.Token)).Select(ToPlan).ToList();
    }

    private async Task<Product> FindPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(422, "planHandle is required.");
        var p = (await AllProducts(ct)).FirstOrDefault(x =>
            string.Equals(x.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        return p ?? throw new BillingException(422, $"Unknown plan '{handle}'.");
    }

    // ------------------------------------------------------------------ subscriptions

    public async Task<SubscriptionDto> Subscribe(ClaimsPrincipal principal, string? planHandle, CancellationToken ct)
    {
        using var cts = WithBudget(ct);
        var token = cts.Token;
        var user = await UserOf(principal);
        var plan = await FindPlan(planHandle, token);
        using var claim = Claim($"subscribe:{user.Id}:{plan.Handle}");
        var customerId = await EnsureCustomerId(user, token);
        var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
        var reference = Guid.NewGuid().ToString("N");
        var write = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true
                        ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                    Reference = reference
                }
            }
        };
        Subscription sub;
        try
        {
            sub = (await Run(() => _client.Subscriptions.CreateSubscription(write, cancellationToken: token),
                e => ListDetail<CreateSubscriptionError>(e, c => c.TryGetErrorListResponse1(out var l) ? l : null),
                true)).Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var found = await FindByReference(reference, token);
            if (found is null) throw;
            sub = found;
        }
        _logger.LogInformation("Created Maxio subscription {Id} for user {User}", sub.Id, user.Id);
        return await Describe(sub, token);
    }

    private async Task<Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkException ex)
        {
            throw Translate(ex, null, false);
        }
    }

    public async Task<SubscriptionDto> Get(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        using var cts = WithBudget(ct);
        return await Describe(await Owned(principal, id, cts.Token), cts.Token);
    }

    private async Task<SubscriptionDto> Describe(Subscription sub, CancellationToken ct, string? note = null)
    {
        var owed = (sub.BalanceInCents ?? 0) > 0;
        if (!owed && sub.Id is int sid)
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) throw new BillingException(502, "Invoice list truncated.");
                var p = page;
                var batch = (await Run(() => _client.Invoices.ListInvoices(
                    new ListInvoicesRequest { SubscriptionId = sid, Page = p, PerPage = PageSize },
                    cancellationToken: ct))).Invoices;
                if (batch.Count == 0) break;
                if (batch.Any(i => (i.Status == InvoiceStatus.Open || i.Status == InvoiceStatus.Processing)
                                   && decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due)
                                   && due > 0))
                {
                    owed = true;
                    break;
                }
            }
        }
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.ToString(), sub.Product is null ? null : ToPlan(sub.Product),
            sub.BalanceInCents ?? 0, !owed, sub.CurrentPeriodEndsAt, sub.NextAssessmentAt, sub.CanceledAt,
            sub.CancelAtEndOfPeriod, sub.AutomaticallyResumeAt, note);
    }

    private static bool Is(Subscription s, params SubscriptionState[] states) =>
        s.State is not null && states.Any(x => x == s.State);

    private async Task<SubscriptionDto> Transition(ClaimsPrincipal principal, int id, string verb,
        Func<Subscription, string?> precheck, Func<Subscription, bool> done,
        Func<CancellationToken, Task> write, CancellationToken ct)
    {
        using var cts = WithBudget(ct);
        var token = cts.Token;
        var sub = await Owned(principal, id, token);
        var problem = precheck(sub);
        if (problem is not null) throw new BillingException(409, problem);
        using var claim = Claim($"{verb}:{id}");
        try
        {
            await write(token);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var after = await ReadSub(id, token);
            if (!done(after)) throw;
            return await Describe(after, token);
        }
        _logger.LogInformation("Maxio subscription {Id}: {Verb}", id, verb);
        return await Describe(await ReadSub(id, token), token);
    }

    public Task<SubscriptionDto> Pause(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, "pause",
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing) ? null
                : $"Cannot pause a subscription that is {s.State}.",
            s => Is(s, SubscriptionState.OnHold),
            t => Run(() => _client.SubscriptionStatus.PauseSubscription(
                    new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => ListDetail<PauseSubscriptionError>(e, c => c.TryGetErrorListResponse1(out var l) ? l : null), true),
            ct);

    public Task<SubscriptionDto> Resume(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, "resume",
            s => Is(s, SubscriptionState.OnHold) ? null : $"Cannot resume a subscription that is {s.State}.",
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue),
            t => Run(() => _client.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => ListDetail<ResumeSubscriptionError>(e, c => c.TryGetErrorListResponse1(out var l) ? l : null), true),
            ct);

    public Task<SubscriptionDto> Cancel(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, "cancel",
            s => Is(s, SubscriptionState.Canceled) ? "The subscription is already canceled." : null,
            s => Is(s, SubscriptionState.Canceled),
            t => Run(() => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
                e => Detail<CancelSubscriptionError>(e,
                    c => c.TryGetCancelSubscriptionErrorResponse(out var x) ? Json(x) : null),
                true),
            ct);

    private Task<SubscriptionResponse> Reactivate(int id, CancellationToken t) =>
        Run(() => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true }
            }, NoRetry, t),
            e => ListDetail<ReactivateSubscriptionError>(e, c => c.TryGetErrorListResponse1(out var l) ? l : null), true);

    public Task<SubscriptionDto> Restart(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, "restart",
            s => Is(s, SubscriptionState.Canceled) ? null : $"Only a canceled subscription can be restarted (it is {s.State}).",
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
            t => Reactivate(id, t), ct);

    public async Task<SubscriptionDto> Switch(ClaimsPrincipal principal, int id, string? handle, CancellationToken ct)
    {
        using var cts = WithBudget(ct);
        var token = cts.Token;
        var sub = await Owned(principal, id, token);
        var plan = await FindPlan(handle, token);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) && !Is(sub, SubscriptionState.Canceled))
            throw new BillingException(409, "The subscription is already on that plan.");
        bool OnNewPlan(Subscription s) => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
            && Is(s, SubscriptionState.Active, SubscriptionState.Trialing);
        using var claim = Claim($"switch:{id}");
        try
        {
            if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            {
                await Run(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: token),
                    e => ListDetail<MigrateSubscriptionProductError>(e, c => c.TryGetErrorListResponse1(out var l) ? l : null),
                    true);
            }
            else if (Is(sub, SubscriptionState.Canceled))
            {
                // Change the product while canceled, then reactivate: the old plan is never billed.
                await Run(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                        }
                    }, NoRetry, token),
                    e => ListDetail<UpdateSubscriptionError>(e, c => c.TryGetErrorListResponse1(out var l) ? l : null),
                    true);
                await Reactivate(id, token);
            }
            else
            {
                throw new BillingException(409, $"Cannot switch plan while the subscription is {sub.State}.");
            }
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var after = await ReadSub(id, token);
            if (!OnNewPlan(after)) throw;
        }
        var final = await ReadSub(id, token);
        if (!OnNewPlan(final))
        {
            _logger.LogError("Switch of subscription {Id} to {Plan} ended in state {State} on plan {Current}",
                id, plan.Handle, final.State, final.Product?.Handle);
            throw new BillingException(502, "The plan switch did not take effect in Maxio.");
        }
        return await Describe(final, token);
    }

    // ------------------------------------------------------------------ usage

    public async Task<DayUsageDto> Usage(ClaimsPrincipal principal, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be formatted yyyy-MM-dd.");
        using var cts = WithBudget(ct);
        var token = cts.Token;
        await Owned(principal, id, token);
        var comps = await Run(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));
        var result = new DayUsageDto(id, date!, new());
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        foreach (var c in comps.Select(x => x.Component).Where(x => x?.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = c!.ComponentId ?? 0;
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) throw new BillingException(502, "Usage list truncated.");
                var p = page;
                var batch = await Run(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PageSize
                }, cancellationToken: token));
                if (batch.Count == 0) break;
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.CreatedAt, QuantityOf(u.Quantity), u.Memo));
                }
            }
            result.Components.Add(new ComponentUsageDto(componentId, c.ComponentHandle, c.Name, c.UnitName,
                entries.Sum(e => e.Quantity), entries));
        }
        return result;
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff

    private static string Slug(string s) =>
        string.Join("-", new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public async Task<PlanDto> AddPlan(AddPlanRequest req, CancellationToken ct)
    {
        using var cts = WithBudget(ct);
        var token = cts.Token;
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice <= 0 || decimal.Round(req.MonthlyPrice, 2) != req.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be positive with at most two decimals.");
        var brands = await _brands.ListAsync(token);
        var brand = req.BrandId is int bid
            ? brands.FirstOrDefault(b => b.Id == bid)
            : brands.FirstOrDefault(b => string.Equals(b.Brand?.Trim(), req.Brand?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null)
            throw new BillingException(422, "brand must be one of the catalog brands: " + string.Join(", ", brands.Select(b => b.Brand)));
        using var claim = Claim($"addplan:{Slug(brand.Brand)}:{Slug(req.Name)}");

        var family = await FindOrCreateFamily(brand.Brand, token);
        var name = req.Name.Trim();
        var existing = await AllProducts(token);
        if (existing.Any(p => p.ProductFamily?.Id == family && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new BillingException(409, $"A plan named '{name}' already exists for brand {brand.Brand}.");
        var write = new CreateProductRequest
        {
            ProductFamilyId = family.ToString(CultureInfo.InvariantCulture),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name,
                    Handle = Slug(brand.Brand + " " + name),
                    Description = string.IsNullOrWhiteSpace(req.Description) ? name : req.Description,
                    PriceInCents = (long)(req.MonthlyPrice * 100m),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    RequireCreditCard = false
                }
            }
        };
        Product created;
        try
        {
            created = (await Run(() => _client.Products.CreateProduct(write, cancellationToken: token),
                e => ListDetail<CreateProductError>(e, c => c.TryGetErrorListResponse1(out var l) ? l : null), true)).Product;
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var found = (await AllProducts(token)).FirstOrDefault(p => p.ProductFamily?.Id == family &&
                string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (found is null) throw;
            created = found;
        }
        _logger.LogInformation("Created Maxio product {Id} in family {Family}", created.Id, family);
        // The create response can omit fields (handle); read the product back for the full record.
        if (created.Id is int newId)
            created = (await Run(() => _client.Products.ReadProduct(
                new ReadProductRequest { ProductId = newId }, cancellationToken: token))).Product;
        return ToPlan(created) with { Brand = brand.Brand };
    }

    private async Task<int> FindOrCreateFamily(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var list = await Run(() => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: ct));
            var f = list.Select(x => x.ProductFamily).Where(x => x is not null && x.ArchivedAt is null).FirstOrDefault(x =>
                string.Equals(x!.Name?.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(x.Handle, Slug(brand), StringComparison.OrdinalIgnoreCase));
            return f?.Id;
        }
        var id = await Find();
        if (id is not null) return id.Value;
        try
        {
            var created = await Run(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } }
                }, cancellationToken: ct),
                e => ListDetail<CreateProductFamilyError>(e, c => c.TryGetErrorListResponse1(out var l) ? l : null), true);
            return created.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family.");
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            return await Find() ?? throw ex;
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        using var cts = WithBudget(ct);
        var token = cts.Token;
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3) throw new BillingException(400, "currency must be a 3-letter code.");
        if (req.Price <= 0) throw new BillingException(400, "price must be positive.");
        var product = (await Run(() => _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId }, cancellationToken: token))).Product;
        var pricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId
            ?? throw new BillingException(422, "The plan has no price point.");
        var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the site's primary currency; price the plan in a non-primary currency.");
        // Whether the currency is enabled on the site is left to Maxio: it answers 422 with its own reason.

        async Task<ProductPricePoint> Point() => (await Run(() => _client.ProductPricePoints.ReadProductPricePoint(
            new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: token))).PricePoint;

        var point = await Point();
        if (point.TrialPriceInCents is > 0 || point.InitialChargeInCents is > 0)
            throw new BillingException(422, "The plan's price point has a trial or setup fee; one currency price cannot cover them.");
        using var claim = Claim($"currency:{planId}:{currency}");
        var exact = (double)req.Price;
        var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        try
        {
            if (existing?.Id is int cid)
            {
                await UpdatePrice(pricePointId, cid, exact, token);
            }
            else
            {
                var created = await Run(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice
                            {
                                Currency = currency, Price = (int)Math.Round(req.Price, MidpointRounding.AwayFromZero),
                                Role = CurrencyPriceRole.Baseline
                            }]
                        }
                    }, cancellationToken: token),
                    e => Detail<CreateProductCurrencyPricesError>(e, c => c.TryGetErrorArrayMapResponse1(out var x) ? Json(x.Errors) : null),
                    true);
                var made = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (made?.Id is int mid && made.Price != exact) await UpdatePrice(pricePointId, mid, exact, token);
            }
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            _logger.LogWarning(ex, "Currency price outcome unknown, verifying");
        }
        var saved = (await Point()).CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        if (saved?.Price is not double stored || Math.Abs(stored - exact) > 0.0001)
            throw new BillingException(502, "The currency price did not take effect in Maxio.");
        return new CurrencyPriceDto(planId, pricePointId, currency, stored);
    }

    private Task<CurrencyPricesResponse> UpdatePrice(int pricePointId, int priceId, double price, CancellationToken t) =>
        Run(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = priceId, Price = price }] }
            }, NoRetry, t),
            e => Detail<UpdateProductCurrencyPricesError>(e, c => c.TryGetErrorArrayMapResponse1(out var x) ? Json(x.Errors) : null),
            true);

    public async Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be formatted yyyy-MM-dd.");
        using var cts = WithBudget(ct);
        var token = cts.Token;
        var sub = await ReadSub(id, token);
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
            throw new BillingException(409, $"A subscription that is {sub.State} is not renewing, so it has no next billing date.");
        var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (at <= DateTimeOffset.UtcNow.AddDays(1))
            throw new BillingException(400, "date must be at least a day in the future.");
        using var claim = Claim($"nextbilling:{id}");
        bool Matches(Subscription s) => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt) is { } n
            && DateOnly.FromDateTime(n.DateTime) == day;
        try
        {
            await Run(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, NoRetry, token),
                e => ListDetail<UpdateSubscriptionError>(e, c => c.TryGetErrorListResponse1(out var l) ? l : null), true);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            if (!Matches(await ReadSub(id, token))) throw;
        }
        var after = await ReadSub(id, token);
        if (!Matches(after))
        {
            _logger.LogError("Next billing date of subscription {Id} is {Actual} after asking for {Wanted}",
                id, after.NextAssessmentAt ?? after.CurrentPeriodEndsAt, day);
            throw new BillingException(502, "Maxio did not store the requested next billing date.");
        }
        return new NextBillingDateDto(id, after.State?.ToString() ?? "", after.NextAssessmentAt ?? after.CurrentPeriodEndsAt);
    }
}
