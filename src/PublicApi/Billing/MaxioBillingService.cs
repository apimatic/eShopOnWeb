using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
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

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>All Maxio calls of the subscription-billing features.</summary>
public class MaxioBillingService
{
    private const string BRAND_FAMILY_PREFIX = "brand-";
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 10;
    private static readonly TimeSpan LockLease = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetryOptions = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------- error boundary ----------

    /// <summary>Runs a Maxio call; every SDK failure becomes a BillingException with a status and reason.</summary>
    public async Task<T> Guard<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestBudget);
        try
        {
            return await action(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException ex) // typed errors, RawError and ResponseDeserializationException
        {
            var status = (int)ex.StatusCode;
            var mapped = status switch
            {
                404 => 404,
                409 => 409,
                >= 400 and < 500 and not 429 => 422,
                _ => 502
            };
            _logger.LogWarning(ex, "Maxio answered {Status}", status);
            throw new BillingException(mapped, $"Maxio refused the request ({status}): {Describe(ex)}");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "Maxio did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "Maxio could not be reached.");
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Maxio call failed");
            throw new BillingException(502, $"Maxio call failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The request took too long.");
        }
    }

    /// <summary>The reason Maxio gave: the error body when there is one, else the SDK message.</summary>
    private static string Describe(ApiException ex)
    {
        try
        {
            var error = ex.GetType().GetProperty("Error")?.GetValue(ex);
            string? body = null;
            if (error is RawError raw) body = raw.ReadAsString();
            else if (error is ApiError typed)
            {
                // typed error: the one TryGet<Payload> accessor that holds a value, else the raw body
                foreach (var m in typed.GetType().GetMethods().Where(m => m.Name.StartsWith("TryGet") && m.Name != "TryGetRawError" && m.GetParameters().Length == 1))
                {
                    var args = new object?[] { null };
                    if (m.Invoke(typed, args) is true && args[0] != null)
                    {
                        body = Flatten(args[0]!);
                        break;
                    }
                }
                if (string.IsNullOrWhiteSpace(body) && typed.TryGetRawError(out var fallback)) body = fallback.ReadAsString();
            }
            if (!string.IsNullOrWhiteSpace(body)) return body.Length > 500 ? body[..500] : body;
        }
        catch (Exception) { }
        return ex.Message;
    }

    private static string Flatten(object payload)
    {
        var parts = new List<string>();
        foreach (var prop in payload.GetType().GetProperties())
        {
            if (prop.GetIndexParameters().Length > 0 || prop.Name == "AdditionalProperties" || prop.Name == "EqualityContract") continue;
            switch (prop.GetValue(payload))
            {
                case null: break;
                case string text: parts.Add(text); break;
                case System.Collections.IDictionary map:
                    foreach (System.Collections.DictionaryEntry e in map) parts.Add($"{e.Key}: {e.Value}");
                    break;
                case System.Collections.IEnumerable items: parts.AddRange(items.Cast<object>().Select(i => i.ToString() ?? "")); break;
                case var other: parts.Add($"{prop.Name}: {other}"); break;
            }
        }
        return string.Join("; ", parts);
    }

    private static bool IsUnknownOutcome(Exception ex) => ex is SdkTimeoutException or SdkConnectionException;

    private static bool Is404(Exception ex) => ex is ApiException { StatusCode: HttpStatusCode.NotFound };

    // ---------- claims (claim -> SDK call -> record) ----------

    private async Task ClaimAsync(string key, string conflictMessage, bool lease)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _db.MaxioClaims.Add(new MaxioClaim { ClaimKey = key, CreatedAt = DateTimeOffset.UtcNow });
            try
            {
                await _db.SaveChangesAsync();
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.ChangeTracker.Clear();
                if (lease && attempt == 0)
                {
                    var existing = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key);
                    if (existing == null || DateTimeOffset.UtcNow - existing.CreatedAt > LockLease)
                    {
                        _db.MaxioClaims.RemoveRange(_db.MaxioClaims.Where(c => c.ClaimKey == key));
                        await _db.SaveChangesAsync();
                        continue;
                    }
                }
                throw new BillingException(409, conflictMessage);
            }
        }
        throw new BillingException(409, conflictMessage);
    }

    private async Task ReleaseAsync(string key)
    {
        _db.ChangeTracker.Clear();
        var claims = await _db.MaxioClaims.Where(c => c.ClaimKey == key).ToListAsync();
        if (claims.Count == 0) return;
        _db.MaxioClaims.RemoveRange(claims);
        await _db.SaveChangesAsync();
    }

    // ---------- plans ----------

    private static PlanDto ToPlan(Product p) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, p.PriceInCents ?? 0, p.Interval,
        p.IntervalUnit?.ToString(), p.ProductFamily?.Handle);

    private static bool IsOffered(Product p) =>
        p.ArchivedAt == null
        && p.ProductFamily is { ArchivedAt: null } f
        && (f.Handle?.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal) ?? false)
        && p.DefaultProductPricePointId != null;

    /// <summary>The set of plans this app offers (also what subscribe and switch check against).</summary>
    public async Task<(List<Product> Plans, bool Truncated)> ListOfferedAsync(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PAGE_SIZE }, cancellationToken: ct);
            foreach (var b in batch)
                if (b.Product != null && IsOffered(b.Product)) result.Add(b.Product);
            if (batch.Count < PAGE_SIZE) return (result, false);
        }
        return (result, true);
    }

    public Task<PlansResponse> ListPlansAsync(CancellationToken ct) => Guard(async t =>
    {
        var (plans, truncated) = await ListOfferedAsync(t);
        return new PlansResponse(plans.Select(ToPlan).ToList(), truncated);
    }, ct);

    private async Task<Product> RequireOfferedAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await ListOfferedAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(502, "The plan list was too long to check; try again later.");
        throw new BillingException(404, $"Plan '{handle}' is not one of the plans on offer.");
    }

    // ---------- subscriptions ----------

    private static bool Owned(Subscription s, string user) =>
        string.Equals(s.Customer?.Reference, user, StringComparison.Ordinal);

    private static bool Paid(Subscription s) =>
        s.BalanceInCents is null
            ? throw new BillingException(502, "Maxio did not report the subscription balance.")
            : s.BalanceInCents <= 0;

    private static SubscriptionDto ToDto(Subscription s, string? note = null) => new(
        s.Id ?? 0, s.State?.ToString(), s.Product?.Handle, s.Product?.Name, s.BalanceInCents, Paid(s),
        s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt, note);

    /// <summary>Reads a subscription and refuses (404) unless it belongs to the caller.</summary>
    private async Task<Subscription> ReadOwnedAsync(int id, string user, CancellationToken ct)
    {
        Subscription? s;
        try
        {
            s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
        }
        catch (Exception ex) when (Is404(ex))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (s == null || !Owned(s, user)) throw new BillingException(404, "Subscription not found.");
        return s;
    }

    public Task<SubscriptionDto> GetAsync(int id, string user, CancellationToken ct) => Guard(async t =>
        ToDto(await ReadOwnedAsync(id, user, t)), ct);

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct) => Guard(async t =>
    {
        var plan = await RequireOfferedAsync(planHandle, t);
        var handle = plan.Handle!;
        var customerId = await EnsureCustomerAsync(user, t);

        var claimKey = $"subscription:{user}:{handle}";
        await ClaimAsync(claimKey, "You already have, or are creating, a subscription to this plan.", lease: false);
        var reference = $"eshop:{user}:{handle}";
        try
        {
            Subscription sub;
            try
            {
                sub = await CreateSubscriptionAsync(customerId, handle, reference, CollectionMethod.Remittance, t);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity
                                          && ex.Message.Contains("collection", StringComparison.OrdinalIgnoreCase))
            {
                sub = await CreateSubscriptionAsync(customerId, handle, reference, CollectionMethod.Invoice, t);
            }
            return ToDto(sub);
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            // The write may have happened: re-find it by its reference; the claim stays if we cannot tell.
            try
            {
                var found = (await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t)).Subscription;
                if (found != null) return ToDto(found);
            }
            catch (ApiException) { }
            throw;
        }
        catch
        {
            await ReleaseAsync(claimKey);
            throw;
        }
    }, ct);

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string handle, string reference, CollectionMethod method, CancellationToken ct)
    {
        var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = handle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = method,
                    Reference = reference,
                }
            }
        }, cancellationToken: ct);
        return response.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            var existing = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct);
            if (existing.Customer?.Id is int id) return id;
        }
        catch (Exception ex) when (Is404(ex)) { }

        var account = await _users.FindByNameAsync(user);
        var email = account?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "The account has no e-mail address on file, which billing requires.");

        var key = $"customer:{user}";
        await ClaimAsync(key, "Your billing profile is being set up; retry in a moment.", lease: true);
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = user, LastName = user, Email = email, Reference = user }
                }
            }, cancellationToken: ct);
            var newId = created.Customer?.Id ?? throw new BillingException(502, "Maxio returned no customer.");
            await ReleaseAsync(key);
            return newId;
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            try
            {
                var found = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct);
                if (found.Customer?.Id is int id) { await ReleaseAsync(key); return id; }
            }
            catch (ApiException) { }
            throw;
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            await ReleaseAsync(key);
            throw;
        }
    }

    /// <summary>
    /// Runs one state-changing call on a caller's subscription under an in-flight lock, then reads it back.
    /// When the connection fails, the write's outcome is settled by re-reading the subscription.
    /// </summary>
    private async Task<SubscriptionDto> MutateAsync(int id, string user, Func<Subscription, string?> precheck,
        Func<Subscription, CancellationToken, Task> write, Func<Subscription, bool> done, CancellationToken ct, string? note = null)
    {
        var current = await ReadOwnedAsync(id, user, ct);
        var refusal = precheck(current);
        if (refusal != null) throw new BillingException(409, refusal);

        var key = $"sublock:{id}";
        await ClaimAsync(key, "Another change to this subscription is in progress.", lease: true);
        try
        {
            try
            {
                await write(current, ct);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var after = await ReadOwnedAsync(id, user, ct);
                if (!done(after)) throw;
            }
            var result = await ReadOwnedAsync(id, user, ct);
            if (!done(result))
                throw new BillingException(502, $"Maxio accepted the call but the subscription is '{result.State}' on '{result.Product?.Handle}', not as requested.");
            return ToDto(result, note);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }

    public Task<SubscriptionDto> PauseAsync(int id, string user, CancellationToken ct) => Guard(t => MutateAsync(id, user,
        s => s.State == SubscriptionState.OnHold ? "The subscription is already paused."
            : s.State == SubscriptionState.Canceled ? "A cancelled subscription cannot be paused." : null,
        async (s, c) => await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        s => s.State == SubscriptionState.OnHold, t), ct);

    public Task<SubscriptionDto> ResumeAsync(int id, string user, CancellationToken ct) => Guard(t => MutateAsync(id, user,
        s => s.State == SubscriptionState.OnHold ? null : "Only a paused subscription can be resumed.",
        async (s, c) => await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
        s => s.State != SubscriptionState.OnHold, t,
        note: "If the renewal date had already passed, resuming bills the subscriber now."), ct);

    public Task<SubscriptionDto> CancelAsync(int id, string user, CancellationToken ct) => Guard(t => MutateAsync(id, user,
        s => s.State == SubscriptionState.Canceled ? "The subscription is already cancelled." : null,
        async (s, c) => await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
        {
            SubscriptionId = id,
            Body = new CancellationRequest { Subscription = new CancellationOptions() }
        }, requestOptions: NoRetryOptions, cancellationToken: c),
        s => s.State == SubscriptionState.Canceled, t), ct);

    public Task<SubscriptionDto> RestartAsync(int id, string user, CancellationToken ct) => Guard(t => MutateAsync(id, user,
        s => s.State == SubscriptionState.Canceled ? null : "Only a cancelled subscription can be restarted.",
        async (s, c) => await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
        }, requestOptions: NoRetryOptions, cancellationToken: c),
        s => s.State != SubscriptionState.Canceled, t), ct);

    public Task<SubscriptionDto> SwitchAsync(int id, string user, string? planHandle, CancellationToken ct) => Guard(async t =>
    {
        var plan = await RequireOfferedAsync(planHandle, t);
        var handle = plan.Handle!;
        return await MutateAsync(id, user,
            s => string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal) ? "The subscription is already on that plan." : null,
            async (s, c) =>
            {
                if (s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing)
                {
                    await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                        }
                    }, cancellationToken: c);
                }
                else
                {
                    // Cancelled (and other non-migratable) subscriptions: immediate product change, stays in its state.
                    await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                    }, cancellationToken: c);
                }
            },
            s => string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal), t);
    }, ct);

    // ---------- usage ----------

    public Task<UsageResponse> UsageAsync(int id, string user, string? date, CancellationToken ct) => Guard(async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date formatted YYYY-MM-DD.");
        await ReadOwnedAsync(id, user, t);

        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
        var rows = new List<UsageComponentDto>();
        foreach (var c in components.Select(x => x.Component))
        {
            if (c?.ComponentId is not int componentId) continue;
            if (c.Kind != ComponentKind.MeteredComponent && c.Kind != ComponentKind.PrepaidUsageComponent) continue;

            decimal sum = 0;
            var count = 0;
            var truncated = false;
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = componentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PAGE_SIZE,
                }, cancellationToken: t);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u == null) continue;
                    // until_date reaches midnight of the next day: keep only usage stamped on the chosen day
                    if (u.CreatedAt is DateTimeOffset at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    count++;
                    sum += QuantityOf(u);
                }
                if (usages.Count < PAGE_SIZE) break;
                if (page == MAX_PAGES) truncated = true;
            }
            rows.Add(new UsageComponentDto(componentId, c.Name, c.Kind?.ToString(), sum, count, truncated));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows.Sum(r => r.Quantity), rows, rows.Any(r => r.Truncated));
    }, ct);

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity == null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && s != null
            && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "Maxio returned a usage quantity in an unreadable form.");
    }

    // ---------- staff: plans ----------

    private static long ToCents(decimal price)
    {
        if (price < 0 || decimal.Round(price, 2) != price) throw new BillingException(400, "monthlyPrice must be a non-negative amount with at most 2 decimals.");
        return (long)(price * 100m);
    }

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length > 60 ? slug[..60] : slug;
    }

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct) => Guard(async t =>
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is null) throw new BillingException(400, "monthlyPrice is required.");
        if (request.BrandId is null) throw new BillingException(400, "brandId is required.");
        var cents = ToCents(request.MonthlyPrice.Value);
        var brand = await _brands.GetByIdAsync(request.BrandId.Value, t);
        if (brand == null) throw new BillingException(404, $"Brand {request.BrandId} is not in the catalog.");
        var slug = Slug(request.Name);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        var familyHandle = $"{BRAND_FAMILY_PREFIX}{brand.Id}";
        var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
        var family = families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle);
        if (family == null)
        {
            var familyKey = $"family:{familyHandle}";
            await ClaimAsync(familyKey, "That brand's plan family is being created; retry in a moment.", lease: true);
            try
            {
                family = (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle }
                    }
                }, cancellationToken: t)).ProductFamily;
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                var again = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
                family = again.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle);
                if (family == null) throw;
            }
            catch
            {
                await ReleaseAsync(familyKey);
                throw;
            }
            await ReleaseAsync(familyKey);
        }
        if (family?.Id == null) throw new BillingException(502, "Maxio returned no product family.");

        var planHandle = $"{familyHandle}-{slug}";
        var planKey = $"plan:{planHandle}";
        await ClaimAsync(planKey, $"A plan named '{request.Name}' already exists for this brand.", lease: false);
        try
        {
            Product? product;
            try
            {
                product = (await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = request.Name!.Trim(),
                            Description = request.Name!.Trim(),
                            Handle = planHandle,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        }
                    }
                }, cancellationToken: t)).Product;
            }
            catch (Exception ex) when (IsUnknownOutcome(ex))
            {
                product = (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = planHandle }, cancellationToken: t)).Product;
                if (product == null) throw;
            }
            return ToPlan(product ?? throw new BillingException(502, "Maxio returned no product."));
        }
        catch (Exception ex) when (!IsUnknownOutcome(ex))
        {
            await ReleaseAsync(planKey);
            throw;
        }
    }, ct);

    private async Task<CurrencyPrice?> ReadCurrencyPriceAsync(int planId, int pricePointId, string currency, CancellationToken ct)
    {
        var point = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true
        }, cancellationToken: ct)).PricePoint;
        return point?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
    }

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct) => Guard(async t =>
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsAsciiLetter))
            throw new BillingException(400, "currency must be a 3-letter ISO code.");
        if (request.Price is null || request.Price < 0) throw new BillingException(400, "price must be a non-negative amount.");
        var price = request.Price.Value;

        Product? product;
        try
        {
            product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product;
        }
        catch (Exception ex) when (Is404(ex))
        {
            throw new BillingException(404, "Plan not found.");
        }
        if (product == null || product.ProductFamily?.Handle?.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal) != true)
            throw new BillingException(404, "Plan not found.");
        if (product.ArchivedAt != null) throw new BillingException(409, "The plan is archived.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        var point = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true
        }, cancellationToken: t)).PricePoint ?? throw new BillingException(502, "Maxio returned no price point.");
        if (point.UseSiteExchangeRate == true)
            throw new BillingException(409, "This plan's currency prices follow the site exchange rate and cannot be set by hand.");
        if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
            throw new BillingException(409, "This plan has a trial price or setup fee, which needs matching currency prices; set it up in Maxio.");

        var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site ?? throw new BillingException(502, "Maxio returned no site.");
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{currency} is the site's own currency; the plan's own price is already in it.");
        if (site.NonPrimaryCurrencies?.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)) != true)
            throw new BillingException(422, $"{currency} is not enabled on the billing site (enabled besides {site.Currency}: "
                + (site.NonPrimaryCurrencies is { Count: > 0 } ? string.Join(", ", site.NonPrimaryCurrencies) : "none") + ").");

        var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        var key = $"currency:{pricePointId}:{currency}";
        await ClaimAsync(key, "A price in that currency is being set; retry in a moment.", lease: true);
        try
        {
            try
            {
                if (existing?.Id is int existingId)
                    await UpdatePriceAsync(pricePointId, existingId, price, t);
                else
                    await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices =
                            [
                                new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Round(price), Role = CurrencyPriceRole.Baseline }
                            ]
                        }
                    }, cancellationToken: t);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex)) { /* settled by the read-back below */ }

            // Read back; the create call takes whole units only, so set the exact amount when it differs.
            var stored = await ReadCurrencyPriceAsync(planId, pricePointId, currency, t);
            if (stored?.Id is int storedId && (stored.Price is null || (decimal)stored.Price.Value != price))
            {
                await UpdatePriceAsync(pricePointId, storedId, price, t);
                stored = await ReadCurrencyPriceAsync(planId, pricePointId, currency, t);
            }
            if (stored?.Price is not double final || (decimal)final != price)
                throw new BillingException(502, "Maxio did not store the requested currency price.");
            return new CurrencyPriceDto(planId, currency, (decimal)final);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }, ct);

    private Task UpdatePriceAsync(int pricePointId, int currencyPriceId, decimal price, CancellationToken ct) =>
        _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
        {
            ProductPricePointId = pricePointId,
            Body = new UpdateCurrencyPricesRequest
            {
                CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }]
            }
        }, cancellationToken: ct);

    // ---------- staff: next billing date ----------

    private static readonly SubscriptionState[] NotRenewing =
    [
        SubscriptionState.Canceled, SubscriptionState.OnHold, SubscriptionState.Expired, SubscriptionState.Suspended,
        SubscriptionState.AwaitingSignup, SubscriptionState.FailedToCreate, SubscriptionState.Pending
    ];

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) => Guard(async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date formatted YYYY-MM-DD.");

        Subscription? current;
        try
        {
            current = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription;
        }
        catch (Exception ex) when (Is404(ex))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (current == null) throw new BillingException(404, "Subscription not found.");
        if (current.State != null && NotRenewing.Any(s => s == current.State))
            throw new BillingException(409, $"A subscription that is '{current.State}' is not billed again, so it has no next billing date to set.");
        if (!string.IsNullOrEmpty(current.SnapDay))
            throw new BillingException(409, "This subscription uses calendar billing: only its day of month can change, not an exact date.");
        var reference = current.CurrentPeriodEndsAt ?? throw new BillingException(409, "The subscription has no billing period to move.");
        var target = new DateTimeOffset(day.ToDateTime(TimeOnly.FromTimeSpan(reference.TimeOfDay)), reference.Offset);
        if (target <= DateTimeOffset.UtcNow) throw new BillingException(400, "The next billing date must be in the future.");

        var key = $"sublock:{id}";
        await ClaimAsync(key, "Another change to this subscription is in progress.", lease: true);
        try
        {
            try
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: t);
            }
            catch (Exception ex) when (IsUnknownOutcome(ex)) { /* settled by the read-back below */ }
            var after = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription
                ?? throw new BillingException(502, "Maxio returned no subscription.");
            if (after.CurrentPeriodEndsAt is not DateTimeOffset ends || DateOnly.FromDateTime(ends.DateTime) != day)
                throw new BillingException(502, "Maxio accepted the call but the billing date did not change to the requested date.");
            return ToDto(after);
        }
        finally
        {
            await ReleaseAsync(key);
        }
    }, ct);
}
