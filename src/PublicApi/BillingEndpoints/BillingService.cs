using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MProduct = MaxioAdvancedBilling.Models.Product;
using MSub = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Subscription billing on top of Maxio (system of record). Every Maxio failure is translated here, in one place,
/// into a <see cref="BillingException"/> carrying an HTTP status and a caller-safe reason.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxProductPages = 25;
    private const int MaxUsagePages = 50;
    private const int MaxInvoicePages = 10;
    private static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(60);

    // Writes are never resent by the SDK: the app owns their outcome (see Write()).
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> users,
        IRepository<CatalogBrand> brands, CatalogContext db, ILogger<BillingService> logger)
    {
        _client = client;
        _users = users;
        _brands = brands;
        _db = db;
        _logger = logger;
    }

    // ---------------------------------------------------------------- budget + error translation

    private async Task<T> Run<T>(CancellationToken requestCt, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        cts.CancelAfter(Ceiling);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!requestCt.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing provider did not answer in time.");
        }
    }

    /// <summary>Calls Maxio and translates every SDK failure into a <see cref="BillingException"/>.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "Billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "Billing provider is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing provider credentials are not usable.");
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var reason = Reason(ex);
        if (status is >= 200 and < 300)
        {
            _logger.LogError(ex, "Maxio answered {Status} with an unreadable body", status);
            return new BillingException(502, "Billing provider returned a response that could not be processed.", ex);
        }
        if (status >= 500 || status is 401 or 403)
        {
            _logger.LogError("Maxio refused with {Status}: {Reason}", status, reason);
            return new BillingException(502, "Billing provider is unavailable.");
        }
        if (status == 429) return new BillingException(503, "Billing provider is busy, try again shortly.");
        _logger.LogWarning("Maxio rejected the request with {Status}: {Reason}", status, reason);
        return new BillingException(status == 404 ? 404 : status == 422 ? 422 : 400, reason);
    }

    private static string Reason(ApiException ex)
    {
        static string FromErrors(ErrorListResponse1? list) => list is null ? "" : string.Join("; ", list.Errors);
        var text = ex switch
        {
            ApiException<RawError> r => SafeRaw(r.Error),
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var l) ? FromErrors(l) : "",
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? FromErrors(l) : "",
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? FromErrors(l) : "",
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? FromErrors(l) : "",
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? FromErrors(l) : "",
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? FromErrors(l) : "",
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var l) ? FromErrors(l) : "",
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var l) ? FromErrors(l) : "",
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Json(m) : "",
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var c) ? Json(c) : "",
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c) ? Json(c) : "",
            _ => "",
        };
        return string.IsNullOrWhiteSpace(text) ? $"Billing provider refused the request (HTTP {(int)ex.StatusCode})." : text;
    }

    private static string Json(object o)
    {
        try { return JsonSerializer.Serialize(o); } catch { return ""; }
    }

    private static string SafeRaw(RawError raw)
    {
        try
        {
            var body = raw.ReadAsString();
            if (string.IsNullOrWhiteSpace(body)) return "";
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("errors", out var errs))
                return errs.ValueKind == JsonValueKind.Array ? string.Join("; ", errs.EnumerateArray().Select(e => e.ToString())) : errs.ToString();
            return body.Length > 300 ? body[..300] : body;
        }
        catch { return ""; }
    }

    private static bool IsNotFound(ApiException ex) => (int)ex.StatusCode == 404;

    /// <summary>
    /// A Maxio write. The SDK never resends it (NoRetry). When the connection fails or the body is unreadable
    /// after Maxio may have acted, the outcome is settled here by re-reading via <paramref name="reconcile"/>;
    /// if that cannot confirm the write, the caller is told the outcome is unknown.
    /// </summary>
    private async Task<T> Write<T>(string what, Func<Task<T>> send, Func<Task<T?>> reconcile) where T : class
    {
        try
        {
            var result = await Call(send);
            _logger.LogInformation("Maxio write {Operation} done", what);
            return result;
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 504)
        {
            _logger.LogWarning("Maxio write {Operation} had an unknown outcome; re-reading", what);
            T? found = null;
            try { found = await Call(reconcile); } catch (BillingException) { }
            if (found is not null) return found;
            throw new BillingException(502, $"The billing provider did not confirm the {what}; its outcome is unknown, check before retrying.");
        }
    }

    // ---------------------------------------------------------------- claims

    /// <summary>Claim (primary-key insert, refused for a second caller) -> SDK call -> release.</summary>
    private async Task<T> WithClaim<T>(string key, Func<Task<T>> body)
    {
        var claim = new MaxioClaim { Key = key.Length > 300 ? key[..300] : key, ClaimedAt = DateTimeOffset.UtcNow };
        try
        {
            _db.MaxioClaims.Add(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "The same request is already in progress, try again shortly.", ex);
        }

        try
        {
            return await body();
        }
        finally
        {
            try
            {
                _db.MaxioClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not release billing claim {Key}", claim.Key);
            }
        }
    }

    // ---------------------------------------------------------------- site / plans

    private async Task<Site> ReadSite() =>
        (await Call(() => _client.Sites.ReadSite())).Site;

    private async Task<(List<MProduct> Products, bool Truncated)> ListPlans(CancellationToken ct)
    {
        var all = new List<MProduct>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var batch = await Call(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null));
            if (batch.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    private async Task<MProduct> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await ListPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is not null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalogue is too large to verify the plan.");
        throw new BillingException(404, $"No plan with handle '{handle}' is available.");
    }

    private static PlanDto ToPlanDto(MProduct p, IReadOnlyList<CatalogBrand> brands)
    {
        var familyName = p.ProductFamily?.Name;
        var brand = familyName is null ? null : brands.FirstOrDefault(b => string.Equals(b.Brand, familyName, StringComparison.OrdinalIgnoreCase));
        return new PlanDto(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents is null ? null : p.PriceInCents / 100m,
            p.Interval, p.IntervalUnit?.Value, familyName, brand?.Id);
    }

    public Task<PlanListResponse> ListPlansAsync(CancellationToken ct) => Run(ct, async c =>
    {
        var (plans, truncated) = await ListPlans(c);
        var brands = await _brands.ListAsync(c);
        return new PlanListResponse(plans.Select(p => ToPlanDto(p, brands)).ToList(), truncated);
    });

    // ---------------------------------------------------------------- customers + ownership

    private async Task<Customer?> FindCustomer(string userName, CancellationToken ct)
    {
        try
        {
            return (await Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct))).Customer;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Customer> GetOrCreateCustomer(string userName, CancellationToken ct)
    {
        var existing = await FindCustomer(userName, ct);
        if (existing is not null) return existing;

        var user = await _users.FindByNameAsync(userName)
            ?? throw new BillingException(404, "The signed-in user does not exist.");
        var email = user.Email ?? userName;
        var local = email.Split('@')[0];
        if (string.IsNullOrWhiteSpace(local)) local = "Shopper";

        return await WithClaim("customer:" + userName, async () =>
        {
            // A concurrent winner may have created it between our read and our claim.
            var again = await FindCustomer(userName, ct);
            if (again is not null) return again;
            var created = await Write("customer creation",
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = userName },
                    },
                }, NoRetry, ct),
                async () =>
                {
                    var c = await FindCustomer(userName, ct);
                    return c is null ? null : new CustomerResponse { Customer = c };
                });
            return created.Customer;
        });
    }

    /// <summary>Reads a subscription only if it belongs to the signed-in shopper; otherwise 404.</summary>
    private async Task<MSub> OwnedSubscription(string userName, int subscriptionId, CancellationToken ct)
    {
        var notFound = new BillingException(404, $"Subscription {subscriptionId} was not found.");
        var customer = await FindCustomer(userName, ct);
        if (customer?.Id is null) throw notFound;
        var mine = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id.Value }, cancellationToken: ct));
        if (!mine.Any(s => s.Subscription?.Id == subscriptionId)) throw notFound;
        return await ReadSub(subscriptionId, ct);
    }

    private async Task<MSub> ReadSub(int id, CancellationToken ct) =>
        (await Call(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription
        ?? throw new BillingException(404, $"Subscription {id} was not found.");

    private static bool Is(SubscriptionState? state, params SubscriptionState[] any) =>
        state is not null && any.Any(a => a == state);

    // ---------------------------------------------------------------- subscription view

    private async Task<SubscriptionDto> ToDto(MSub s, CancellationToken ct)
    {
        var balance = s.BalanceInCents ?? 0;
        var paid = balance <= 0;
        var complete = true;
        if (paid && s.Id is int id)
        {
            var site = await ReadSite();
            if (site.RelationshipInvoicingEnabled == true)
                (paid, complete) = await NoOpenInvoices(id, ct);
        }
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, paid, complete, balance,
            s.CurrentPeriodEndsAt, s.CanceledAt, s.PaymentCollectionMethod?.Value);
    }

    private async Task<(bool Paid, bool Complete)> NoOpenInvoices(int subscriptionId, CancellationToken ct)
    {
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var res = await Call(() => _client.Invoices.ListInvoices(
                new ListInvoicesRequest { SubscriptionId = subscriptionId, Page = page, PerPage = PageSize }, cancellationToken: ct));
            foreach (var inv in res.Invoices)
            {
                if (!(inv.Status == InvoiceStatus.Open || inv.Status == InvoiceStatus.Pending || inv.Status == InvoiceStatus.Processing)) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return (false, true);
            }
            if (res.Invoices.Count < PageSize) return (true, true);
        }
        return (false, false); // never claim "owes nothing" on partial data
    }

    public Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct) => Run(ct, async c =>
        await ToDto(await OwnedSubscription(user, id, c), c));

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct) => Run(ct, async c =>
    {
        var plan = await RequirePlan(planHandle, c);
        var site = await ReadSite();
        var customer = await GetOrCreateCustomer(user, c);
        var customerId = customer.Id ?? throw new BillingException(502, "Billing provider returned a customer without an id.");

        return await WithClaim($"subscribe:{user}:{plan.Handle}", async () =>
        {
            var reference = Guid.NewGuid().ToString("N");
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var response = await Write("subscription",
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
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
                }, NoRetry, c),
                async () =>
                {
                    try { return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: c); }
                    catch (ApiException ex) when (IsNotFound(ex)) { return null; }
                });
            return await ToDto(response.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription."), c);
        });
    });

    // ---------------------------------------------------------------- state changes

    private async Task<SubscriptionDto> StateChange(string user, int id, string what, string needs,
        Func<MSub, bool> allowed, Func<CancellationToken, Task<SubscriptionResponse>> send,
        Func<MSub, bool> reached, CancellationToken ct)
    {
        var sub = await OwnedSubscription(user, id, ct);
        if (!allowed(sub))
            throw new BillingException(409, $"Cannot {what} a subscription that is '{sub.State?.Value}'; {needs}.");
        var res = await Write(what, () => send(ct), async () =>
        {
            var now = await ReadSub(id, ct);
            return reached(now) ? new SubscriptionResponse { Subscription = now } : null;
        });
        return await ToDto(res.Subscription ?? await ReadSub(id, ct), ct);
    }

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) => Run(ct, c =>
        StateChange(user, id, "pause", "only active or trialing subscriptions can be paused",
            s => Is(s.State, SubscriptionState.Active, SubscriptionState.Trialing),
            t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            s => Is(s.State, SubscriptionState.OnHold), c));

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) => Run(ct, c =>
        StateChange(user, id, "resume", "only paused (on hold) subscriptions can be resumed",
            s => Is(s.State, SubscriptionState.OnHold),
            t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            s => !Is(s.State, SubscriptionState.OnHold), c));

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) => Run(ct, c =>
        StateChange(user, id, "cancel", "it is already canceled",
            s => !Is(s.State, SubscriptionState.Canceled),
            t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            s => Is(s.State, SubscriptionState.Canceled), c));

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) => Run(ct, c =>
        StateChange(user, id, "restart", "only canceled subscriptions can be restarted",
            s => Is(s.State, SubscriptionState.Canceled),
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                // The default would clear what the shopper still owes and falsify "paid".
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, NoRetry, t),
            s => !Is(s.State, SubscriptionState.Canceled), c));

    public Task<SubscriptionDto> SwitchPlanAsync(string user, int id, string? planHandle, CancellationToken ct) => Run(ct, async c =>
    {
        var plan = await RequirePlan(planHandle, c);
        var sub = await OwnedSubscription(user, id, c);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");

        Func<CancellationToken, Task<SubscriptionResponse>> send;
        if (Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
        {
            send = t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                },
            }, NoRetry, t);
        }
        else if (Is(sub.State, SubscriptionState.Canceled))
        {
            // Migration is refused for canceled subscriptions; the product is changed through an update instead.
            send = t => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
            }, NoRetry, t);
        }
        else
        {
            throw new BillingException(409, $"Cannot switch plan of a subscription that is '{sub.State?.Value}'; resume or restart it first.");
        }

        var res = await Write("plan switch", () => send(c), async () =>
        {
            var now = await ReadSub(id, c);
            return string.Equals(now.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                ? new SubscriptionResponse { Subscription = now } : null;
        });
        return await ToDto(res.Subscription ?? await ReadSub(id, c), c);
    });

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> UsageAsync(string user, int id, string? date, CancellationToken ct) => Run(ct, async c =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        await OwnedSubscription(user, id, c);

        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c));
        var metered = comps.Select(x => x.Component)
            .Where(x => x is not null && x.Kind == ComponentKind.MeteredComponent && x.ArchivedAt is null && x.ComponentId is not null)
            .ToList();

        var since = new DateTimeOffset(day, TimeSpan.Zero);
        var until = since.AddDays(1); // the end bound is inclusive: filtered back to the single day below
        var truncated = false;
        var result = new List<ComponentUsageDto>();
        foreach (var comp in metered)
        {
            var entries = new List<UsageEntryDto>();
            var pageDone = false;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var batch = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(comp!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: c));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is null || u.CreatedAt.Value.Date != day.Date) continue;
                    entries.Add(new UsageEntryDto(u.Id, QuantityOf(u.Quantity), u.Memo, u.CreatedAt));
                }
                if (batch.Count < PageSize) { pageDone = true; break; }
            }
            if (!pageDone) truncated = true;
            result.Add(new ComponentUsageDto(comp!.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName,
                entries.Sum(e => e.Quantity), entries));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    });

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string s) =>
        Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest req, CancellationToken ct) => Run(ct, async c =>
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.Price is null || req.Price <= 0 || decimal.Round(req.Price.Value, 2) != req.Price.Value)
            throw new BillingException(400, "price must be a positive monthly amount with at most two decimals.");

        var brands = await _brands.ListAsync(c);
        var brand = req.CatalogBrandId is not null
            ? brands.FirstOrDefault(b => b.Id == req.CatalogBrandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null) throw new BillingException(404, "The brand is not one of the shop's catalog brands.");

        var handle = $"{Slug(brand.Brand)}-{Slug(req.Name)}";
        if (handle.Length > 100) handle = handle[..100];

        return await WithClaim($"plan:{brand.Id}:{Slug(req.Name)}", async () =>
        {
            var exists = true;
            try
            {
                await Call(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c));
            }
            catch (BillingException ex) when (ex.StatusCode == 404)
            {
                exists = false;
            }
            if (exists) throw new BillingException(409, $"A plan named '{req.Name}' already exists for brand '{brand.Brand}'.");

            var familyId = await FamilyFor(brand, c);
            var created = await Write("plan creation",
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = req.Name.Trim(),
                            Handle = handle,
                            Description = string.IsNullOrWhiteSpace(req.Description) ? req.Name.Trim() : req.Description.Trim(),
                            PriceInCents = (long)decimal.Round(req.Price.Value * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, NoRetry, c),
                async () =>
                {
                    try { return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c); }
                    catch (ApiException ex) when (IsNotFound(ex)) { return null; }
                });
            return ToPlanDto(created.Product, brands);
        });
    });

    private async Task<int> FamilyFor(CatalogBrand brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var fams = await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return fams.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f.ArchivedAt is null && string.Equals(f.Name, brand.Brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var existing = await Find();
        if (existing is not null) return existing.Value;

        return await WithClaim($"family:{brand.Id}", async () =>
        {
            var again = await Find();
            if (again is not null) return again.Value;
            var made = await Write("brand family creation",
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = Slug(brand.Brand) },
                    },
                }, NoRetry, ct),
                async () =>
                {
                    var id = await Find();
                    return id is null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id } };
                });
            return made.ProductFamily?.Id ?? throw new BillingException(502, "Billing provider returned no product family.");
        });
    }

    public Task<CurrencyPriceResponse> AddCurrencyPriceAsync(int planId, CreateCurrencyPriceRequest req, CancellationToken ct) => Run(ct, async c =>
    {
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || !Regex.IsMatch(currency, "^[A-Z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter currency code.");
        if (req.Price is null || req.Price <= 0 || req.Price != decimal.Truncate(req.Price.Value) || req.Price > int.MaxValue)
            throw new BillingException(400, "price must be a positive whole number of currency units.");

        var (plans, truncated) = await ListPlans(c);
        var plan = plans.FirstOrDefault(p => p.Id == planId);
        if (plan is null)
            throw truncated ? new BillingException(503, "The plan catalogue is too large to verify the plan.")
                            : new BillingException(404, $"Plan {planId} was not found.");

        var site = await ReadSite();
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the site's own currency; give another currency.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is not a currency enabled on the billing site.");

        var pricePointId = plan.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point to price.");

        return await WithClaim($"currency:{planId}:{currency}", async () =>
        {
            var res = await Write("currency price",
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = currency, Price = (int)req.Price.Value, Role = CurrencyPriceRole.Baseline },
                        },
                    },
                }, NoRetry, c),
                async () =>
                {
                    var pp = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    {
                        ProductId = ProductIdModel.Int(planId),
                        PricePointId = PricePointIdModel.Int(pricePointId),
                        CurrencyPrices = true,
                    }, cancellationToken: c);
                    var found = pp.PricePoint?.CurrencyPrices?.Where(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
                    return found is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = found } : null;
                });
            return new CurrencyPriceResponse(planId, res.CurrencyPrices
                .Select(p => new CurrencyPriceDto(p.Id, p.Currency, p.Price, p.FormattedPrice)).ToList());
        });
    });

    // ---------------------------------------------------------------- staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken ct) => Run(ct, async c =>
    {
        if (string.IsNullOrWhiteSpace(dateText)
            || !DateTimeOffset.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            throw new BillingException(400, "nextBillingDate is required and must be a date formatted YYYY-MM-DD.");
        var day = parsed.Date;
        if (day <= DateTime.UtcNow.Date) throw new BillingException(400, "nextBillingDate must be a future date.");

        var sub = await ReadSub(id, c);
        // Staff may only touch subscribers of this shop.
        var reference = sub.Customer?.Reference;
        if (string.IsNullOrEmpty(reference) || await _users.FindByNameAsync(reference) is null)
            throw new BillingException(404, $"Subscription {id} was not found.");
        if (!Is(sub.State, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"The next billing date of a '{sub.State?.Value}' subscription cannot be changed.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "Calendar-billed subscriptions do not support a custom next billing date.");

        var at = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, TimeSpan.Zero);
        bool Matches(MSub s) => s.CurrentPeriodEndsAt?.Date == day || s.NextAssessmentAt?.Date == day;

        var res = await Write("next billing date",
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, NoRetry, c),
            async () =>
            {
                var now = await ReadSub(id, c);
                return Matches(now) ? new SubscriptionResponse { Subscription = now } : null;
            });

        var after = res.Subscription ?? await ReadSub(id, c);
        if (!Matches(after))
            throw new BillingException(502, $"The billing provider did not move the next billing date to {day:yyyy-MM-dd}.");
        return await ToDto(after, c);
    });
}
