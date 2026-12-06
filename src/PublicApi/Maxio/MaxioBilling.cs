using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out: answered with this 4xx/5xx status and reason.</summary>
public class MaxioProblemException : Exception
{
    public int Status { get; }
    public MaxioProblemException(int status, string reason, Exception? inner = null) : base(reason, inner) => Status = status;
}

public record PlanDto(int Id, string? Handle, string? Name, string? Description, long? PriceInCents, decimal? Price,
    int? Interval, string? IntervalUnit, BrandRef? Brand);
public record BrandRef(int? Id, string? Name);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string State, int? PlanId, string? PlanHandle, string? PlanName, string? PaymentCollectionMethod,
    long? BalanceInCents, bool Paid, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);
public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);
public record ComponentUsageDto(int? ComponentId, string? Handle, string? Name, string? UnitName, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Usages, bool Truncated);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);
public record CurrencyPriceDto(int? Id, string? Currency, double? Price, string? FormattedPrice, string? Role);
public record NextBillingDto(int SubscriptionId, DateTimeOffset NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt,
    string? PaymentCollectionMethod, string BillingMode);

/// <summary>
/// The one place that calls Maxio. Owns the whole-call time budget, the error translation,
/// the claims that stop duplicate writes and the settling of writes whose outcome is unknown.
/// </summary>
public class MaxioBilling
{
    private const int PageSize = 200;
    private const int MaxProductPages = 25;
    private const int MaxInvoicePages = 10;
    private const int MaxUsagePages = 20;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(5);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, CatalogContext db, IRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ boundary

    private static MaxioProblemException Problem(int status, string reason, Exception? inner = null) => new(status, reason, inner);

    private static int Map(HttpStatusCode code, bool write = false)
    {
        var c = (int)code;
        return c switch
        {
            400 or 404 or 409 or 422 or 429 => c,
            401 or 403 => 500,
            >= 400 and < 500 => 422,
            _ => 502,
        };
    }

    private static string RawText(ApiError e) => e.TryGetRawError(out var r) ? r.ReadAsString() : string.Empty;
    private static string Errs(ErrorListResponse1 b) => string.Join("; ", b.Errors);
    private static string Json(object? o) => o is null ? string.Empty : JsonSerializer.Serialize(o);

    private async Task<T> Run<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (MaxioProblemException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Problem(504, "Billing system did not answer in time.");
        }
        catch (ApiException<RawError> ex) { throw Translate(ex, ex.Error.ReadAsString()); }
        catch (ApiException<CreateProductError> ex) { throw Translate(ex, ex.Error.TryGetErrorListResponse1(out var b) ? Errs(b) : RawText(ex.Error)); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Translate(ex, ex.Error.TryGetErrorListResponse1(out var b) ? Errs(b) : RawText(ex.Error)); }
        catch (ApiException<CreateProductCurrencyPricesError> ex) { throw Translate(ex, ex.Error.TryGetErrorArrayMapResponse1(out var b) ? Json(b.Errors) : RawText(ex.Error)); }
        catch (ApiException<UpdateProductCurrencyPricesError> ex) { throw Translate(ex, ex.Error.TryGetErrorArrayMapResponse1(out var b) ? Json(b.Errors) : RawText(ex.Error)); }
        catch (ApiException<CreateCustomerError> ex) { throw Translate(ex, ex.Error.TryGetCustomerErrorResponse1(out var b) ? Json(b.Errors) : RawText(ex.Error)); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Translate(ex, ex.Error.TryGetErrorListResponse1(out var b) ? Errs(b) : RawText(ex.Error)); }
        catch (ApiException<FindSubscriptionError> ex) { throw Translate(ex, RawText(ex.Error)); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Translate(ex, ex.Error.TryGetErrorListResponse1(out var b) ? Errs(b) : RawText(ex.Error)); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Translate(ex, ex.Error.TryGetErrorListResponse1(out var b) ? Errs(b) : RawText(ex.Error)); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Translate(ex, ex.Error.TryGetErrorListResponse1(out var b) ? Errs(b) : RawText(ex.Error)); }
        catch (ApiException<CancelSubscriptionError> ex) { throw Translate(ex, ex.Error.TryGetCancelSubscriptionErrorResponse(out var b) ? Json(b) : RawText(ex.Error)); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Translate(ex, ex.Error.TryGetErrorListResponse1(out var b) ? Errs(b) : RawText(ex.Error)); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Translate(ex, ex.Error.TryGetErrorListResponse1(out var b) ? Errs(b) : RawText(ex.Error)); }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio answered {Status} with a body the SDK could not read", (int)ex.StatusCode);
            throw Problem(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw Problem(504, "Billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw Problem(502, "Billing system unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or not applied");
            throw Problem(500, "Billing system credentials are not configured correctly.", ex);
        }
    }

    private MaxioProblemException Translate(ApiException ex, string text)
    {
        var status = Map(ex.StatusCode);
        if (status >= 500) _logger.LogError("Maxio {Method} answered {Status}: {Text}", ex.Method, (int)ex.StatusCode, text);
        else _logger.LogWarning("Maxio {Method} answered {Status}: {Text}", ex.Method, (int)ex.StatusCode, text);
        var reason = status == 500 ? "Billing system refused our credentials." :
            string.IsNullOrWhiteSpace(text) ? $"Billing system answered {(int)ex.StatusCode}." : $"Billing system: {text}";
        return Problem(status, reason, ex);
    }

    private static bool IsStatus(ApiException ex, int status) => (int)ex.StatusCode == status;

    // ------------------------------------------------------------------ claims

    /// <summary>Claim → (caller's SDK call) → release. The store (primary key) refuses a second claim.</summary>
    private async Task Claim(string key, string? reference, CancellationToken ct, string busy)
    {
        for (var attempt = 0; ; attempt++)
        {
            _db.MaxioClaims.Add(new MaxioClaim { Key = key, Reference = reference, CreatedUtc = DateTime.UtcNow });
            try
            {
                await _db.SaveChangesAsync(ct);
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (attempt == 0 && existing != null && DateTime.UtcNow - existing.CreatedUtc > StaleClaim && TransientKey(key))
                {
                    await Release(key);
                    continue;
                }
                throw Problem(409, busy, ex);
            }
        }
    }

    private static bool TransientKey(string key) => key.StartsWith("sub:") || key.StartsWith("currency:");

    private async Task Release(string key)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row == null) return;
        _db.MaxioClaims.Remove(row);
        await _db.SaveChangesAsync();
    }

    private async Task<T> WithClaim<T>(string key, string busy, CancellationToken ct, Func<Task<T>> body)
    {
        await Claim(key, null, ct, busy);
        try { return await body(); }
        finally { await Release(key); }
    }

    // ------------------------------------------------------------------ helpers

    private static bool Offered(Product p) => p.ArchivedAt == null && p.RequireCreditCard != true;

    private static decimal? Dollars(long? cents) => cents is null ? null : cents.Value / 100m;

    private static BrandRef? BrandOf(Product p)
    {
        var fam = p.ProductFamily;
        if (fam == null) return null;
        var m = Regex.Match(fam.Handle ?? string.Empty, "^brand-(\\d+)$");
        return m.Success ? new BrandRef(int.Parse(m.Groups[1].Value), fam.Name) : new BrandRef(null, fam.Name);
    }

    private static PlanDto ToDto(Product p) => new(p.Id ?? 0, p.Handle, p.Name, p.Description, p.PriceInCents,
        Dollars(p.PriceInCents), p.Interval, p.IntervalUnit?.ToString(), BrandOf(p));

    /// <summary>All products (hand-paged); the result says when the page cap cut it short.</summary>
    private async Task<(List<Product> Products, bool Truncated)> AllProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product));
            if (batch.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    /// <summary>The plan the shop offers under this handle; refuses anything else.</summary>
    private async Task<Product> OfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw Problem(400, "A plan handle is required.");
        var (products, truncated) = await AllProducts(ct);
        var plan = products.FirstOrDefault(p => Offered(p) && string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated) throw Problem(502, "The plan list is too long to verify the plan.");
        throw Problem(422, $"'{handle}' is not a plan you can subscribe to.");
    }

    private async Task<MaxioSubscription> GetOwned(int id, string user, CancellationToken ct)
    {
        MaxioSubscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when (IsStatus(ex, 404))
        {
            throw Problem(404, "Subscription not found.");
        }
        if (sub == null || !string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw Problem(404, "Subscription not found.");
        return sub;
    }

    private async Task<MaxioSubscription> Reread(int id, CancellationToken ct) =>
        (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
        ?? throw Problem(502, "Billing system returned no subscription.");

    private static bool IsLive(MaxioSubscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    /// <summary>
    /// Runs a write once (no SDK retries). If the connection fails after Maxio may have acted,
    /// re-reads the subscription and accepts the write when it shows the target.
    /// </summary>
    private async Task<MaxioSubscription> SubWrite(int id, CancellationToken ct, Func<Task> write, Func<MaxioSubscription, bool> reached)
    {
        try
        {
            await write();
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Outcome of write on subscription {Id} unknown; re-reading", id);
            try
            {
                var seen = await Reread(id, CancellationToken.None);
                if (reached(seen)) return seen;
            }
            catch (Exception inner) when (inner is SdkException or MaxioProblemException) { }
            throw Problem(502, "The change may or may not have been applied; check the subscription before retrying.", ex);
        }
        return await Reread(id, ct);
    }

    private async Task<SubscriptionDto> View(MaxioSubscription s, CancellationToken ct)
    {
        var balance = s.BalanceInCents ?? 0;
        var paid = balance <= 0 && !await HasOpenDue(s.Id ?? 0, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.ToString() ?? string.Empty, s.Product?.Id, s.Product?.Handle, s.Product?.Name,
            s.PaymentCollectionMethod?.ToString(), s.BalanceInCents, paid, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private async Task<bool> HasOpenDue(int subscriptionId, CancellationToken ct)
    {
        try
        {
            for (var page = 1; page <= MaxInvoicePages; page++)
            {
                var res = await _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = subscriptionId,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);
                foreach (var inv in res.Invoices)
                {
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return true;
                }
                if (res.Invoices.Count < PageSize) return false;
            }
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            // Site without invoice listing: the subscription balance alone answers.
            _logger.LogWarning("Invoice listing refused with {Status}; using balance only", (int)ex.StatusCode);
            return false;
        }
        throw Problem(502, "Too many open invoices to confirm the subscription is paid.");
    }

    // ------------------------------------------------------------------ F1 plans

    public Task<PlanListDto> ListPlans(CancellationToken ct) => Run(ct, async c =>
    {
        var (products, truncated) = await AllProducts(c);
        return new PlanListDto(products.Where(Offered).Select(ToDto).ToList(), truncated);
    });

    // ------------------------------------------------------------------ F2 subscribe

    private async Task<Customer> CustomerFor(string user, CancellationToken ct)
    {
        async Task<Customer?> Find()
        {
            try
            {
                return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct)).Customer;
            }
            catch (ApiException<RawError> ex) when (IsStatus(ex, 404)) { return null; }
        }

        var found = await Find();
        if (found != null) return found;

        var identity = await _users.FindByNameAsync(user);
        var email = identity?.Email;
        if (string.IsNullOrWhiteSpace(email)) throw Problem(422, "Your account has no email address, which billing requires.");
        var local = email.Split('@')[0];

        var key = $"customer:{user}";
        await Claim(key, user, ct, "Your billing profile is being created; retry shortly.");
        try
        {
            return (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = user },
                },
            }, NoRetry, ct)).Customer;
        }
        catch (SdkConnectionException)
        {
            var settled = await Find();
            if (settled != null) return settled;
            await Release(key);
            throw;
        }
        catch
        {
            await Release(key);
            throw;
        }
    }

    public Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct) => Run(ct, async c =>
    {
        var plan = await OfferedPlan(planHandle, c);
        var site = (await _client.Sites.ReadSite(cancellationToken: c)).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var customer = await CustomerFor(user, c);

        var reference = Guid.NewGuid().ToString("N");
        var key = $"subscribe:{user}:{plan.Handle}";
        await Claim(key, reference, c, "You already have a subscription to this plan, or one is being created.");
        MaxioSubscription? created = null;
        try
        {
            try
            {
                created = (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customer.Id,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        },
                    },
                }, NoRetry, c)).Subscription;
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Outcome of subscribe unknown; looking up by reference {Reference}", reference);
                try
                {
                    created = (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: CancellationToken.None)).Subscription;
                }
                catch (Exception inner) when (inner is SdkException) { }
                if (created == null) throw Problem(502, "The subscription may or may not have been created; check your subscriptions before retrying.", ex);
            }
            if (created == null) throw Problem(502, "Billing system returned no subscription.");
        }
        catch
        {
            if (created == null) await Release(key);
            throw;
        }
        return await View(created, c);
    });

    // ------------------------------------------------------------------ F3 page

    public Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct) => Run(ct, async c =>
        await View(await GetOwned(id, user, c), c));

    // ------------------------------------------------------------------ F4 pause / resume

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) => Run(ct, async c =>
    {
        var sub = await GetOwned(id, user, c);
        if (!IsLive(sub)) throw Problem(409, $"A subscription that is {sub.State} cannot be paused.");
        return await WithClaim($"sub:{id}", "Another change to this subscription is in progress.", c, async () =>
        {
            var after = await SubWrite(id, c, () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, c),
                s => s.State == SubscriptionState.OnHold);
            return await View(after, c);
        });
    });

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) => Run(ct, async c =>
    {
        var sub = await GetOwned(id, user, c);
        if (sub.State != SubscriptionState.OnHold) throw Problem(409, $"Only a paused subscription can be resumed; this one is {sub.State}.");
        return await WithClaim($"sub:{id}", "Another change to this subscription is in progress.", c, async () =>
        {
            var after = await SubWrite(id, c, () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, c),
                IsLive);
            return await View(after, c);
        });
    });

    // ------------------------------------------------------------------ F5 cancel / restart

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) => Run(ct, async c =>
    {
        var sub = await GetOwned(id, user, c);
        if (sub.State == SubscriptionState.Canceled) throw Problem(409, "The subscription is already cancelled.");
        return await WithClaim($"sub:{id}", "Another change to this subscription is in progress.", c, async () =>
        {
            var after = await SubWrite(id, c, () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() },
            }, NoRetry, c), s => s.State == SubscriptionState.Canceled);
            return await View(after, c);
        });
    });

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) => Run(ct, async c =>
    {
        var sub = await GetOwned(id, user, c);
        if (sub.State != SubscriptionState.Canceled) throw Problem(409, $"Only a cancelled subscription can be restarted; this one is {sub.State}.");
        return await WithClaim($"sub:{id}", "Another change to this subscription is in progress.", c, async () =>
        {
            var after = await SubWrite(id, c, () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = Resume_(true) },
            }, NoRetry, c), IsLive);
            if (!IsLive(after)) throw Problem(502, $"The subscription is {after.State} after the restart.");
            return await View(after, c);
        });
    });

    private static MaxioAdvancedBilling.Models.AnyOf.Resume Resume_(bool value) => MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(value);

    // ------------------------------------------------------------------ F6 switch

    public Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct) => Run(ct, async c =>
    {
        var sub = await GetOwned(id, user, c);
        var plan = await OfferedPlan(planHandle, c);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw Problem(409, "The subscription is already on that plan.");
        if (!IsLive(sub) && sub.State != SubscriptionState.Canceled)
            throw Problem(409, $"A subscription that is {sub.State} cannot be switched; resume or settle it first.");

        return await WithClaim($"sub:{id}", "Another change to this subscription is in progress.", c, async () =>
        {
            bool OnTarget(MaxioSubscription s) => IsLive(s) && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal);
            MaxioSubscription after;
            if (IsLive(sub))
            {
                after = await SubWrite(id, c, () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } },
                }, NoRetry, c), OnTarget);
            }
            else
            {
                after = await SwitchCancelled(id, plan, c, OnTarget);
            }
            if (!OnTarget(after)) throw Problem(502, "The switch did not take effect in the billing system.");
            return await View(after, c);
        });
    });

    private async Task<MaxioSubscription> SwitchCancelled(int id, Product plan, CancellationToken c, Func<MaxioSubscription, bool> onTarget)
    {
        // Preferred: change the product on the cancelled subscription, then reactivate it onto the new plan.
        try
        {
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
            }, NoRetry, c);
            return await SubWrite(id, c, () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest(),
            }, NoRetry, c), onTarget);
        }
        catch (ApiException<UpdateSubscriptionError> ex) when (IsStatus(ex, 422))
        {
            _logger.LogWarning("Maxio refused a product change on cancelled subscription {Id}; reactivating then migrating", id);
        }

        await SubWrite(id, c, () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest(),
        }, NoRetry, c), IsLive);
        return await SubWrite(id, c, () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
        {
            SubscriptionId = id,
            Body = new SubscriptionProductMigrationRequest
            {
                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true },
            },
        }, NoRetry, c), onTarget);
    }

    // ------------------------------------------------------------------ F7 usage

    public Task<UsageDto> Usage(string user, int id, string? date, CancellationToken ct) => Run(ct, async c =>
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw Problem(400, "Query parameter 'date' is required in the form YYYY-MM-DD.");
        await GetOwned(id, user, c);

        var comps = (await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c))
            .Select(x => x.Component)
            .Where(x => x != null && x.Kind == ComponentKind.MeteredComponent && x.ComponentId != null)
            .ToList();

        var since = new DateTimeOffset(day, TimeSpan.Zero);
        var results = new List<ComponentUsageDto>();
        foreach (var comp in comps)
        {
            var entries = new List<UsageEntryDto>();
            var truncated = true;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = since.AddDays(1),
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: c);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // Timestamps come back in the site's zone; keep only that calendar day.
                    if (u.CreatedAt == null || u.CreatedAt.Value.Date != day.Date) continue;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, QuantityOf(u.Quantity), u.Memo));
                }
                if (batch.Count < PageSize) { truncated = false; break; }
            }
            results.Add(new ComponentUsageDto(comp!.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName,
                entries.Sum(e => e.Quantity), entries, truncated));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), results, results.Any(r => r.Truncated));
    });

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ F8 new plan

    private static string Slug(string name) => Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, string? brandName, CancellationToken ct) => Run(ct, async c =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw Problem(400, "A plan name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw Problem(400, "The monthly price must be a positive amount with at most two decimals.");
        var slug = Slug(name);
        if (slug.Length == 0) throw Problem(400, "The plan name must contain letters or digits.");

        var brands = await _brands.ListAsync(c);
        CatalogBrand? brand = brandId != null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brandName?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null) throw Problem(422, "The brand must be one of the brands in the shop's catalog.");

        var family = await EnsureFamily(brand, c);
        var handle = $"b{brand.Id}-{slug}";
        var key = $"plan:{handle}";
        await Claim(key, handle, c, "A plan with this name already exists for this brand, or is being created.");
        Product? created = null;
        try
        {
            try
            {
                created = (await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = $"handle:{family}",
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            PriceInCents = (long)decimal.Round(monthlyPrice.Value * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, NoRetry, c)).Product;
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Outcome of plan creation unknown; looking up handle {Handle}", handle);
                try { created = (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: CancellationToken.None)).Product; }
                catch (Exception inner) when (inner is SdkException) { }
                if (created == null) throw Problem(502, "The plan may or may not have been created; list the plans before retrying.", ex);
            }
        }
        catch
        {
            if (created == null) await Release(key);
            throw;
        }
        return ToDto(created);
    });

    /// <summary>The Maxio product family that stands for a catalog brand; created on first use.</summary>
    private async Task<string> EnsureFamily(CatalogBrand brand, CancellationToken c)
    {
        var handle = $"brand-{brand.Id}";
        async Task<bool> Exists() =>
            (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: c))
                .Any(f => f.ProductFamily?.Handle == handle);

        if (await Exists()) return handle;
        var key = $"family:{brand.Id}";
        try
        {
            await Claim(key, handle, c, "The brand's product family is being created; retry shortly.");
        }
        catch (MaxioProblemException)
        {
            // Someone else holds the claim: use the family if it now exists, otherwise ask the caller to retry.
            if (await Exists()) return handle;
            throw;
        }
        try
        {
            await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } },
            }, NoRetry, c);
        }
        catch (SdkConnectionException)
        {
            if (!await Exists())
            {
                await Release(key);
                throw;
            }
        }
        catch
        {
            await Release(key);
            throw;
        }
        return handle;
    }

    // ------------------------------------------------------------------ F9 currency price

    public Task<(CurrencyPriceDto Price, bool Created)> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Run(ct, async c =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw Problem(400, "The currency must be a three-letter code such as EUR.");
        if (price is null || price <= 0) throw Problem(400, "The price must be a positive amount.");
        var code = currency.Trim().ToUpperInvariant();

        var site = (await _client.Sites.ReadSite(cancellationToken: c)).Site;
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw Problem(422, $"{code} is the site's own currency; change the plan price instead.");
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw Problem(422, allowed.Count == 0
                ? "The billing site has no additional currencies enabled."
                : $"{code} is not enabled on the billing site; enabled: {string.Join(", ", allowed)}.");

        Product product;
        try { product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: c)).Product; }
        catch (ApiException<RawError> ex) when (IsStatus(ex, 404)) { throw Problem(404, "Plan not found."); }
        var pricePointId = product.DefaultProductPricePointId ?? throw Problem(422, "The plan has no default price point.");

        async Task<ProductPricePoint> Point() => (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId,
            PricePointId = pricePointId,
            CurrencyPrices = true,
        }, cancellationToken: c)).PricePoint;

        var point = await Point();
        if (point.Type == PricePointType.Custom) throw Problem(422, "Currency prices cannot be set on a custom price point.");
        if (point.TrialPriceInCents != null || point.InitialChargeInCents != null)
            throw Problem(422, "This plan has a trial or set-up price; its currency prices need those roles too, which this endpoint does not set.");

        return await WithClaim($"currency:{planId}:{code}", "A price change for this plan and currency is in progress.", c, async () =>
        {
            var existing = point.CurrencyPrices?.FirstOrDefault(p =>
                string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);
            var created = existing == null;
            var whole = decimal.Truncate(price.Value);
            try
            {
                if (existing == null)
                {
                    var res = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = code, Price = (int)whole, Role = CurrencyPriceRole.Baseline } },
                        },
                    }, NoRetry, c);
                    existing = res.CurrencyPrices.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
                }
                if (existing?.Id != null && (decimal)(existing.Price ?? double.NaN) != price.Value)
                {
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value } },
                        },
                    }, NoRetry, c);
                }
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Outcome of currency price write unknown; re-reading price point");
                var seen = await Point();
                var match = seen.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);
                if (match == null || (decimal)(match.Price ?? double.NaN) != price.Value)
                    throw Problem(502, "The price may or may not have been saved; check the plan before retrying.", ex);
            }

            var after = (await Point()).CurrencyPrices?.FirstOrDefault(p =>
                string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);
            if (after == null || (decimal)(after.Price ?? double.NaN) != price.Value)
                throw Problem(502, "The billing system did not store the requested price.");
            return (new CurrencyPriceDto(after.Id, after.Currency, after.Price, after.FormattedPrice, after.Role?.ToString()), created);
        });
    });

    // ------------------------------------------------------------------ F10 next billing date

    public Task<NextBillingDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Run(ct, async c =>
    {
        DateTimeOffset when;
        if (DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            when = new DateTimeOffset(day.AddHours(12), TimeSpan.Zero);
        else if (!string.IsNullOrWhiteSpace(date) && date.Contains('T') &&
                 DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out when) &&
                 Regex.IsMatch(date, "(Z|[+-]\\d\\d:\\d\\d)$")) { }
        else throw Problem(400, "The date must be YYYY-MM-DD or an ISO-8601 timestamp with an offset.");
        if (when <= DateTimeOffset.UtcNow) throw Problem(400, "The next billing date must be in the future.");

        MaxioSubscription sub;
        try { sub = await Reread(id, c); }
        catch (ApiException<RawError> ex) when (IsStatus(ex, 404)) { throw Problem(404, "Subscription not found."); }
        if (!IsLive(sub)) throw Problem(409, $"A subscription that is {sub.State} is not billed on a schedule.");
        if (sub.CancelAtEndOfPeriod == true || sub.DelayedCancelAt != null)
            throw Problem(409, "The subscription is set to cancel, so it will not be billed again.");
        if (sub.SnapDay != null) throw Problem(409, "Calendar-billing subscriptions cannot have their billing date moved.");

        return await WithClaim($"sub:{id}", "Another change to this subscription is in progress.", c, async () =>
        {
            var after = await SubWrite(id, c, () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
            }, NoRetry, c), s => s.CurrentPeriodEndsAt != null && s.CurrentPeriodEndsAt.Value.UtcDateTime.Date == when.UtcDateTime.Date);
            var mode = after.PaymentCollectionMethod == CollectionMethod.Automatic
                ? "The saved card is charged on that date."
                : "An invoice is issued to the subscriber on that date for them to pay.";
            return new NextBillingDto(id, when, after.CurrentPeriodEndsAt, after.PaymentCollectionMethod?.ToString(), mode);
        });
    });
}
