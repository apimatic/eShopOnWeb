using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models;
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
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>An answer the app gives with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) { Status = status; }
}

/// <summary>All Maxio-backed billing operations; Maxio is the system of record.</summary>
public class BillingService
{
    private const int PER_PAGE = 200;
    private const int PLAN_PAGE_CAP = 50;
    private const int USAGE_PAGE_CAP = 50;
    private const int INVOICE_PAGE_CAP = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    // Serialises first-time creations inside this process (Maxio also refuses duplicate handles/references).
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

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

    // ------------------------------------------------------------------ plumbing

    public static string Caller(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user identity.");
        return name;
    }

    /// <summary>Runs one request with a total budget and translates every SDK failure into a status + reason.</summary>
    public async Task<IResult> RunAsync(HttpContext http, Func<CancellationToken, Task<object>> body, int successStatus = 200)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            var result = await body(cts.Token);
            return successStatus == 201 ? Results.Json(result, statusCode: 201) : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: ex.Status);
        }
        catch (ApiException ex)
        {
            return Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            return Results.Json(new { error = "Maxio did not answer in time; the outcome of the request is unknown." }, statusCode: 504);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            return Results.Json(new { error = "Maxio could not be reached; the outcome of the request is unknown." }, statusCode: 502);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable");
            return Results.Json(new { error = "Billing is not available." }, statusCode: 502);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(new { error = "The request took too long; the outcome is unknown." }, statusCode: 504);
        }
    }

    private IResult Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = Describe(ex);
        _logger.LogWarning("Maxio answered {Status}: {Detail}", status, detail);
        if (ex is ResponseDeserializationException)
            return Results.Json(new { error = "Maxio returned a response that could not be processed." }, statusCode: status >= 400 && status < 500 ? status : 502);
        if (status is 401 or 403 or 429)
            return Results.Json(new { error = "Billing is temporarily unavailable." }, statusCode: status == 429 ? 503 : 502);
        if (status is >= 400 and < 500)
            return Results.Json(new { error = detail }, statusCode: status);
        return Results.Json(new { error = "Maxio failed to process the request." }, statusCode: 502);
    }

    private static string Describe(ApiException ex)
    {
        try
        {
            if (ex is ApiException<RawError> raw) return Trim(raw.Error.ReadAsString());
            // typed {Operation}Error body: serialise what the SDK parsed so Maxio's reason reaches the caller
            var err = ex.GetType().GetProperty("Error")?.GetValue(ex);
            if (err != null)
            {
                // every typed {Operation}Error exposes public TryGet{Body}(out T) accessors; take the one that holds the parsed body
                foreach (var m in err.GetType().GetMethods().Where(m => m.Name.StartsWith("TryGet") && m.Name != "TryGetRawError" && m.GetParameters().Length == 1))
                {
                    var args = new object?[] { null };
                    if (m.Invoke(err, args) is true && args[0] != null)
                    {
                        if (args[0] is RawError r) return Trim(r.ReadAsString());
                        return Trim(JsonSerializer.Serialize(args[0], args[0]!.GetType()));
                    }
                }
                if (err is ApiError ae && ae.TryGetRawError(out var raw2)) return Trim(raw2.ReadAsString());
            }
        }
        catch (Exception) { /* fall through */ }
        return $"Maxio refused the request (HTTP {(int)ex.StatusCode}).";
    }

    private static string Trim(string s) => s.Length > 800 ? s[..800] : s;

    private static BillingException NotFound(string what) => new(404, $"{what} was not found.");

    private static async Task<T> Locked<T>(string key, Func<Task<T>> action)
    {
        var sem = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync();
        try { return await action(); }
        finally { sem.Release(); }
    }

    // ------------------------------------------------------------------ plans

    public record PlanDto(int Id, string? Handle, string? Name, decimal Price, int Interval, string? IntervalUnit, string? Brand);

    private static PlanDto ToPlan(Product p) => new(p.Id ?? 0, p.Handle, p.Name, (p.PriceInCents ?? 0) / 100m,
        p.Interval ?? 0, p.IntervalUnit?.ToString(), p.ProductFamily?.Name);

    private async Task<(List<Product> Items, bool Truncated)> ListPlansAsync(CancellationToken ct)
    {
        var items = new List<Product>();
        for (var page = 1; page <= PLAN_PAGE_CAP; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: ct);
            items.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null)!);
            if (batch.Count < PER_PAGE) return (items, false);
        }
        return (items, true);
    }

    public async Task<object> GetPlans(CancellationToken ct)
    {
        var (items, truncated) = await ListPlansAsync(ct);
        return new { plans = items.Select(ToPlan), truncated };
    }

    private async Task<Product> OfferedPlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (items, truncated) = await ListPlansAsync(ct);
        var plan = items.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan == null)
            throw truncated ? new BillingException(503, "The plan list could not be fully read; try again.")
                            : new BillingException(404, $"Plan '{handle}' is not offered.");
        return plan;
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<Customer> EnsureCustomer(string caller, CancellationToken ct)
    {
        async Task<Customer?> Find()
        {
            try
            {
                return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = caller }, cancellationToken: ct)).Customer;
            }
            catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
        }

        var found = await Find();
        if (found != null) return found;

        return await Locked("customer|" + caller.ToLowerInvariant(), async () =>
        {
            var again = await Find();
            if (again != null) return again;

            var user = await _users.FindByNameAsync(caller);
            var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : caller;
            var local = email.Split('@')[0];
            var parts = local.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var first = parts.Length > 0 ? parts[0] : caller;
            var last = parts.Length > 1 ? parts[^1] : first;
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = caller }
                }
            }, cancellationToken: ct);
            return created.Customer ?? throw new BillingException(502, "Maxio returned no customer.");
        });
    }

    private async Task<Subscription> OwnedSubscription(string caller, int id, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { throw NotFound("Subscription"); }
        if (sub == null || !string.Equals(sub.Customer?.Reference, caller, StringComparison.OrdinalIgnoreCase))
            throw NotFound("Subscription");
        return sub;
    }

    private static object Summary(Subscription s) => new
    {
        id = s.Id,
        state = s.State?.ToString(),
        plan = new { id = s.Product?.Id, handle = s.Product?.Handle, name = s.Product?.Name },
    };

    public async Task<object> Subscribe(string caller, string? planHandle, CancellationToken ct)
    {
        var plan = await OfferedPlanByHandle(planHandle, ct);
        var customer = await EnsureCustomer(caller, ct);
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        // No card: remittance on relationship-invoicing sites, invoice otherwise.
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customer.Id,
                    PaymentCollectionMethod = method,
                }
            }
        }, cancellationToken: ct);
        var sub = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        return Summary(sub);
    }

    public async Task<object> GetSubscription(string caller, int id, CancellationToken ct)
    {
        var sub = await OwnedSubscription(caller, id, ct);
        var owes = (sub.BalanceInCents ?? 0) > 0;
        var complete = true;
        if (!owes)
        {
            complete = false;
            for (var page = 1; page <= INVOICE_PAGE_CAP && !owes; page++)
            {
                var batch = await _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = id, Status = InvoiceStatus.Open, Page = page, PerPage = PER_PAGE
                }, cancellationToken: ct);
                var invoices = batch.Invoices ?? new List<Invoice>();
                owes = invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && d > 0);
                if (invoices.Count < PER_PAGE) { complete = true; break; }
            }
        }
        var paid = !owes && complete;
        return new
        {
            id = sub.Id,
            state = sub.State?.ToString(),
            plan = new { id = sub.Product?.Id, handle = sub.Product?.Handle, name = sub.Product?.Name },
            paid,
            balanceInCents = sub.BalanceInCents,
            nextBillingDate = sub.CurrentPeriodEndsAt,
        };
    }

    public async Task<object> Pause(string caller, int id, CancellationToken ct)
    {
        await OwnedSubscription(caller, id, ct);
        var r = await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return Summary(r.Subscription!);
    }

    public async Task<object> Resume(string caller, int id, CancellationToken ct)
    {
        await OwnedSubscription(caller, id, ct);
        var r = await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return Summary(r.Subscription!);
    }

    public async Task<object> Cancel(string caller, int id, CancellationToken ct)
    {
        await OwnedSubscription(caller, id, ct);
        var r = await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return Summary(r.Subscription!);
    }

    public async Task<object> Restart(string caller, int id, CancellationToken ct)
    {
        await OwnedSubscription(caller, id, ct);
        var r = await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
        }, cancellationToken: ct);
        return Summary(r.Subscription!);
    }

    public async Task<object> Switch(string caller, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await OfferedPlanByHandle(planHandle, ct);
        var sub = await OwnedSubscription(caller, id, ct);
        if (sub.State == SubscriptionState.Canceled)
        {
            // A cancelled subscription cannot be migrated; change its product in place so it stays
            // cancelled but sits on the new plan (a later restart reactivates it onto that plan).
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
            }, cancellationToken: ct);
        }
        else
        {
            await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                },
            }, cancellationToken: ct);
        }
        var after = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        if (after == null || !string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(502, "Maxio did not put the subscription on the new plan.");
        return Summary(after);
    }

    public async Task<object> Usage(string caller, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        await OwnedSubscription(caller, id, ct);

        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
        var truncated = false;
        var result = new List<object>();
        foreach (var c in components.Select(x => x.Component).Where(c => c?.Kind == ComponentKind.MeteredComponent && c.ComponentId != null))
        {
            var entries = new List<(long? Id, string? Memo, DateTimeOffset? At, string Qty)>();
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);
            var done = false;
            for (var page = 1; page <= USAGE_PAGE_CAP; page++)
            {
                var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PER_PAGE,
                }, cancellationToken: ct);
                foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                {
                    // keep only usage whose own (site-local) calendar date is the requested day
                    if (u!.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    var q = u.Quantity;
                    var qty = q != null && q.TryGetString(out var s) ? s : q != null && q.TryGetInt(out var i) ? i.ToString(CultureInfo.InvariantCulture) : "0";
                    entries.Add((u.Id, u.Memo, u.CreatedAt, qty));
                }
                if (batch.Count < PER_PAGE) { done = true; break; }
            }
            if (!done) truncated = true;
            decimal total = 0;
            foreach (var e in entries) if (decimal.TryParse(e.Qty, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) total += d;
            result.Add(new
            {
                componentId = c!.ComponentId,
                handle = c.ComponentHandle,
                name = c.Name,
                unit = c.UnitName,
                totalQuantity = total,
                usages = entries.Select(e => new { id = e.Id, quantity = e.Qty, memo = e.Memo, createdAt = e.At }),
            });
        }
        return new { subscriptionId = id, date = day.ToString("yyyy-MM-dd"), components = result, truncated };
    }

    // ------------------------------------------------------------------ staff

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray();
        var s = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return s.Length == 0 ? "plan" : s;
    }

    private static long ToCents(decimal price) => (long)Math.Round(price * 100m, 0, MidpointRounding.AwayFromZero);

    public async Task<object> CreatePlan(string? name, decimal? price, JsonElement brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price is null or < 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new BillingException(400, "price must be a non-negative amount with at most two decimals.");

        // the brand must be one of the shop's catalog brands (by id or by name)
        var brandText = brand.ValueKind switch
        {
            JsonValueKind.String => brand.GetString(),
            JsonValueKind.Number => brand.GetRawText(),
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(brandText)) throw new BillingException(400, "brand is required (a catalog brand id or name).");
        var catalog = await _brands.ListAsync(ct);
        var match = catalog.FirstOrDefault(b => string.Equals(b.Brand, brandText.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? (int.TryParse(brandText, out var bid) ? catalog.FirstOrDefault(b => b.Id == bid) : null);
        if (match == null) throw new BillingException(400, $"'{brandText}' is not one of the catalog brands.");

        var family = await Locked("family|" + match.Id, async () =>
        {
            var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
            var existing = families.Select(f => f.ProductFamily).FirstOrDefault(f =>
                f != null && f.ArchivedAt == null && string.Equals(f.Name, match.Brand, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;
            var made = await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = match.Brand } }
            }, cancellationToken: ct);
            return made.ProductFamily ?? throw new BillingException(502, "Maxio returned no product family.");
        });

        var created = await _client.Products.CreateProduct(new CreateProductRequest
        {
            ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name.Trim(),
                    Handle = Slug(name),
                    Description = name.Trim(),
                    PriceInCents = ToCents(price.Value),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                }
            }
        }, cancellationToken: ct);
        var p = created.Product ?? throw new BillingException(502, "Maxio returned no product.");
        return new { id = p.Id, handle = p.Handle, name = p.Name, price = (p.PriceInCents ?? 0) / 100m, brand = new { id = match.Id, name = match.Brand } };
    }

    public async Task<object> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price is null or <= 0) throw new BillingException(400, "price must be a positive amount.");
        var code = currency.Trim().ToUpperInvariant();

        Product product;
        try { product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct)).Product!; }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { throw NotFound("Plan"); }
        var ppId = product.DefaultProductPricePointId ?? throw new BillingException(404, "The plan has no price point.");

        async Task<IReadOnlyList<CurrencyPrice>> Read() =>
            (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            { ProductId = planId, PricePointId = ppId, CurrencyPrices = true }, cancellationToken: ct)).PricePoint?.CurrencyPrices ?? new List<CurrencyPrice>();

        var current = await Read();
        var existing = current.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        if (existing?.Id == null)
        {
            await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = ppId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new List<CreateProductCurrencyPrice>
                    {
                        new() { Currency = code, Price = (int)Math.Round(price.Value, 0, MidpointRounding.AwayFromZero), Role = CurrencyPriceRole.Baseline }
                    }
                }
            }, cancellationToken: ct);
            existing = (await Read()).FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        }
        if (existing?.Id == null) throw new BillingException(502, "Maxio did not record the currency price.");
        if (existing.Price != (double)price.Value)
        {
            await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = ppId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = existing.Id.Value, Price = (double)price.Value } }
                }
            }, cancellationToken: ct);
        }
        var final = (await Read()).FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        return new { planId, currency = code, price = final?.Price ?? (double)price.Value };
    }

    public async Task<object> SetNextBillingDate(int subscriptionId, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var r = await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = subscriptionId,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
        }, cancellationToken: ct);
        var sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        return new { subscriptionId, nextBillingDate = sub?.CurrentPeriodEndsAt ?? r.Subscription?.CurrentPeriodEndsAt };
    }
}
