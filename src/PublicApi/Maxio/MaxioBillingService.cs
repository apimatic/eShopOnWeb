using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// All calls to Maxio. Every failure leaves this class as a <see cref="MaxioBillingException"/> carrying an HTTP
/// status and a caller-safe reason.
/// </summary>
public class MaxioBillingService
{
    private const int PAGE_SIZE = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    // Writes are never resent by the SDK: the app owns write retries and settles unknown outcomes by re-reading.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _users = users;
        _log = log;
    }

    // ------------------------------------------------------------------ F1 plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        var (products, truncated) = await OfferedProductsAsync(ct);
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        return new ListPlansResponse
        {
            Plans = products.Select(p => ToPlan(p, brands)).ToList(),
            Truncated = truncated
        };
    }

    // ------------------------------------------------------------------ F2 subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        if (string.IsNullOrWhiteSpace(planHandle)) throw Bad("planHandle is required.");
        var handle = planHandle.Trim();
        await RequireOfferedAsync(handle, ct);

        var site = await ReadSiteAsync(ct);
        var customerId = await EnsureCustomerAsync(user, ct);

        return await WithClaimAsync($"sub:{user}:{handle}", "A subscription to this plan is already being created.", async () =>
        {
            var reference = Guid.NewGuid().ToString("N");   // reconciliation key for an unknown outcome
            var request = new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = customerId,
                        Reference = reference,
                        // No card: pay by invoice / remittance, never an automatic charge.
                        PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true
                            ? CollectionMethod.Remittance
                            : CollectionMethod.Invoice
                    }
                }
            };

            Subscription? created;
            try
            {
                var response = await CallA<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(request, NoRetry, ct), ListDetail, write: true);
                created = response.Subscription;
            }
            catch (MaxioBillingException ex) when (ex.OutcomeUnknown)
            {
                created = await FindByReferenceAsync(reference, ct);   // settle: did the write land?
                if (created == null) throw;
            }

            if (created?.Id == null) throw Upstream("Maxio did not return the new subscription.");
            _log.LogInformation("Maxio subscription {SubscriptionId} created for plan {Plan}", created.Id, handle);
            return ToSubscription(created);
        });
    }

    // ------------------------------------------------------------------ F3 subscription page

    public async Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        var sub = await ReadOwnedAsync(user, id, ct);
        var dto = ToSubscription(sub);
        dto.Paid = await IsPaidAsync(sub, ct);
        return dto;
    }

    // ------------------------------------------------------------------ F4 pause / resume

    public async Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        var sub = await ReadOwnedAsync(user, id, ct);
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
            throw Conflict($"A subscription that is {StateText(sub)} cannot be paused; only active or trialing ones can.");

        return await WriteStateAsync(id, s => s.State == SubscriptionState.OnHold, async () =>
            (await CallA<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(
                    new PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, ct), ListDetail, write: true)).Subscription, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        var sub = await ReadOwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.OnHold)
            throw Conflict($"A subscription that is {StateText(sub)} cannot be resumed; only paused (on hold) ones can.");

        return await WriteStateAsync(id, s => s.State != SubscriptionState.OnHold, async () =>
            (await CallA<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(
                    new ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, ct), ListDetail, write: true)).Subscription, ct);
    }

    // ------------------------------------------------------------------ F5 cancel / restart

    public async Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        var sub = await ReadOwnedAsync(user, id, ct);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired || sub.State == SubscriptionState.FailedToCreate)
            throw Conflict($"A subscription that is {StateText(sub)} cannot be cancelled.");

        return await WriteStateAsync(id, s => s.State == SubscriptionState.Canceled, async () =>
            (await CallA<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(
                    new CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, ct),
                e => e.TryGetCancelSubscriptionErrorResponse(out var r)
                        ? (r.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors)
                           : r.TryGetSingleErrorResponse1(out var s) ? s.Error : null)
                        : null,
                write: true)).Subscription, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        var sub = await ReadOwnedAsync(user, id, ct);
        if (sub.State != SubscriptionState.Canceled)
            throw Conflict($"A subscription that is {StateText(sub)} cannot be restarted; only cancelled ones can.");

        return await WithClaimAsync($"restart:{id}", "This subscription is already being restarted.", () =>
            WriteStateAsync(id, s => s.State != SubscriptionState.Canceled, () => ReactivateAsync(id, ct), ct));
    }

    private async Task<Subscription?> ReactivateAsync(int id, CancellationToken ct) =>
        (await CallA<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true }   // a debt survives cancel + restart
                }, NoRetry, ct), ListDetail, write: true)).Subscription;

    // ------------------------------------------------------------------ F6 switch

    public async Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        if (string.IsNullOrWhiteSpace(planHandle)) throw Bad("planHandle is required.");
        planHandle = planHandle.Trim();
        var sub = await ReadOwnedAsync(user, id, ct);
        var target = await RequireOfferedAsync(planHandle, ct);
        if (target.Id == null) throw Upstream("Maxio returned a plan without an id.");
        if (sub.Product?.Id == target.Id) throw Conflict("The subscription is already on that plan.");
        var targetId = target.Id.Value;

        return await WithClaimAsync($"switch:{id}", "This subscription is already being switched.", async () =>
        {
            Func<Subscription, bool> onTarget = s => s.Product?.Id == targetId;

            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                return await WriteStateAsync(id, onTarget, async () =>
                {
                    try
                    {
                        return await MigrateAsync(id, targetId, preservePeriod: true, ct);
                    }
                    catch (MaxioBillingException ex) when (ex.StatusCode == 422 && ex.Message.Contains("eligible", StringComparison.OrdinalIgnoreCase))
                    {
                        // Not eligible for a prorated migration: start a new period on the new plan instead.
                        return await MigrateAsync(id, targetId, preservePeriod: false, ct);
                    }
                }, ct);
            }

            if (sub.State == SubscriptionState.Expired || sub.State == SubscriptionState.FailedToCreate
                || sub.State == SubscriptionState.AwaitingSignup || sub.State == SubscriptionState.Pending
                || sub.State == SubscriptionState.Assessing || sub.State == null)
                throw Conflict($"A subscription that is {StateText(sub)} cannot be switched to another plan.");

            // Cancelled and other states: change the product, then (for a cancelled one) bring it back on the new plan.
            var changed = await WriteStateAsync(id, onTarget, async () =>
                (await CallA<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductId = targetId } }
                    }, NoRetry, ct), ListDetail, write: true)).Subscription, ct);

            if (sub.State != SubscriptionState.Canceled) return changed;

            return await WriteStateAsync(id, s => s.State != SubscriptionState.Canceled && onTarget(s), () => ReactivateAsync(id, ct), ct);
        });
    }

    private async Task<Subscription?> MigrateAsync(int id, int targetId, bool preservePeriod, CancellationToken ct) =>
        (await CallA<SubscriptionResponse, MigrateSubscriptionProductError>(
            () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration
                    {
                        ProductId = targetId,
                        PreservePeriod = preservePeriod
                    }
                }
            }, NoRetry, ct), ListDetail, write: true)).Subscription;

    // ------------------------------------------------------------------ F7 usage

    public async Task<UsageResponse> GetUsageAsync(string user, int id, DateOnly day, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        await ReadOwnedAsync(user, id, ct);

        var components = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, null, ct));

        var result = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        // Maxio reads until_date as midnight: widen the window and filter on the local date ourselves.
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-1);
        var until = since.AddDays(3);

        foreach (var item in components.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = item!.ComponentId!.Value;
            decimal sum = 0;
            for (int page = 1; ; page++)
            {
                if (page > 50) { result.Truncated = true; break; }
                var pageNumber = page;
                var rows = await CallRaw(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = pageNumber,
                    PerPage = PAGE_SIZE
                }, null, ct));

                foreach (var u in rows.Select(r => r.Usage))
                {
                    if (u?.CreatedAt == null) continue;
                    if (DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;   // the offset Maxio returned = site zone
                    sum += ParseQuantity(u.Quantity);
                }
                if (rows.Count < PAGE_SIZE) break;
            }
            result.Components.Add(new ComponentUsageDto
            {
                ComponentId = componentId,
                Name = item.Name,
                UnitName = item.UnitName,
                Quantity = sum
            });
            result.Total += sum;
        }
        return result;
    }

    // ------------------------------------------------------------------ F8 new plan

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? price, int? brandId, string? description, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        if (string.IsNullOrWhiteSpace(name)) throw Bad("name is required.");
        if (price == null) throw Bad("price is required.");
        if (price < 0) throw Bad("price cannot be negative.");
        var cents = price.Value * 100m;
        if (cents != decimal.Truncate(cents) || cents > long.MaxValue / 2) throw Bad("price must have at most two decimals.");
        if (brandId == null) throw Bad("brandId is required.");
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == brandId.Value, ct);
        if (brand == null) throw Bad($"Brand {brandId} is not a brand of the shop's catalog.");

        var slug = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) throw Bad("name must contain letters or digits.");
        var handle = $"eshop-{brand.Id}-{slug}";
        if (handle.Length > 120) throw Bad("name is too long.");

        var family = await EnsureFamilyAsync(brand, ct);

        return await WithClaimAsync($"plan:{handle}", "A plan with that name is already being created.", async () =>
        {
            var request = new CreateProductRequest
            {
                ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = handle,
                        Description = string.IsNullOrWhiteSpace(description) ? name.Trim() : description.Trim(),
                        PriceInCents = (long)cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false
                    }
                }
            };

            Product? product;
            try
            {
                product = (await CallA<ProductResponse, CreateProductError>(
                    () => _client.Products.CreateProduct(request, NoRetry, ct), ListDetail, write: true)).Product;
            }
            catch (MaxioBillingException ex) when (ex.StatusCode == 422 && ex.Message.Contains("handle", StringComparison.OrdinalIgnoreCase))
            {
                throw Conflict($"A plan named '{name.Trim()}' already exists for this brand.");
            }
            catch (MaxioBillingException ex) when (ex.OutcomeUnknown)
            {
                product = await TryReadProductByHandleAsync(handle, ct);   // settle
                if (product == null) throw;
            }
            if (product == null) throw Upstream("Maxio did not return the new plan.");
            _log.LogInformation("Maxio product {ProductId} created for brand {BrandId}", product.Id, brand.Id);
            return ToPlan(product, new List<CatalogBrand> { brand });
        });
    }

    // ------------------------------------------------------------------ F9 currency price

    public async Task<CurrencyPricesResponse> CreateCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw Bad("currency must be a three-letter currency code.");
        currency = currency.Trim().ToUpperInvariant();
        if (price == null) throw Bad("price is required.");
        if (price < 0) throw Bad("price cannot be negative.");
        var cents = price.Value * 100m;
        if (cents != decimal.Truncate(cents) || cents > int.MaxValue) throw Bad("price must have at most two decimals.");

        var product = (await CallRaw(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, null, ct))).Product;
        if (product == null) throw NotFound("Plan not found.");
        if (product.DefaultProductPricePointId == null) throw Conflict("The plan has no default price point to price in another currency.");

        var site = await ReadSiteAsync(ct);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw Bad($"{currency} is the shop's own currency; the plan's price already is in it.");
        if (site.NonPrimaryCurrencies is { Count: > 0 } allowed && !allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw Bad($"{currency} is not a currency the billing site supports.");

        var pricePointId = product.DefaultProductPricePointId.Value;
        var priceInMinorUnits = (int)cents;
        var code = currency;
        return await WithClaimAsync($"ccy:{planId}:{code}", "That currency price is already being created.", async () =>
        {
            var request = new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new List<CreateProductCurrencyPrice>
                    {
                        new() { Currency = code, Price = priceInMinorUnits, Role = CurrencyPriceRole.Baseline }
                    }
                }
            };

            IReadOnlyList<CurrencyPrice>? prices;
            try
            {
                prices = (await CallA<MaxioAdvancedBilling.Models.CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(request, NoRetry, ct),
                    e => e.TryGetErrorArrayMapResponse1(out var m) && m.Errors != null
                            ? string.Join("; ", m.Errors.SelectMany(kv => kv.Value.ValueKind == System.Text.Json.JsonValueKind.Array
                                    ? kv.Value.EnumerateArray().Select(v => $"{kv.Key}: {v.GetString()}")
                                    : new[] { $"{kv.Key}: {kv.Value}" }).Distinct()) : null,
                    write: true)).CurrencyPrices;
            }
            catch (MaxioBillingException ex) when (ex.OutcomeUnknown)
            {
                var point = await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true
                }, null, ct));
                prices = point.PricePoint?.CurrencyPrices;
                if (prices == null || !prices.Any(p => p.Currency == code)) throw;
            }

            return new CurrencyPricesResponse
            {
                PlanId = planId,
                CurrencyPrices = (prices ?? Array.Empty<CurrencyPrice>())
                    .Select(p => new CurrencyPriceDto { Currency = p.Currency, Price = (decimal?)p.Price, FormattedPrice = p.FormattedPrice })
                    .ToList()
            };
        });
    }

    // ------------------------------------------------------------------ F10 next billing date

    public async Task<NextBillingDateResponse> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        using var budget = Budget(ref ct);
        var sub = (await CallRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, null, ct))).Subscription
                  ?? throw NotFound("Subscription not found.");
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
            throw Conflict($"The next billing date of a subscription that is {StateText(sub)} cannot be set; only active or trialing ones are billed.");

        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);   // noon of that day in the site's zone
        if (at <= DateTimeOffset.UtcNow.AddHours(1)) throw Bad("The next billing date must be in the future.");

        var dto = await WriteStateAsync(id, s => s.NextAssessmentAt != null && DateOnly.FromDateTime(s.NextAssessmentAt.Value.DateTime) == date, async () =>
            (await CallA<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, NoRetry, ct), ListDetail, write: true)).Subscription, ct);

        // The update's answer may not carry the new date: read it back.
        var after = (await CallRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, null, ct))).Subscription;
        return new NextBillingDateResponse
        {
            SubscriptionId = id,
            State = after?.State?.Value ?? dto.State,
            NextBillingAt = after?.NextAssessmentAt ?? dto.NextBillingAt
        };
    }

    // ================================================================== helpers

    private static string? ListDetail(CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null;
    private static string? ListDetail(PauseSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null;
    private static string? ListDetail(ResumeSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null;
    private static string? ListDetail(ReactivateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null;
    private static string? ListDetail(MigrateSubscriptionProductError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null;
    private static string? ListDetail(UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null;
    private static string? ListDetail(CreateProductError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null;
    private static string? ListDetail(CreateProductFamilyError e) => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null;
    private static string? ListDetail(CreateCustomerError e) => e.TryGetCustomerErrorResponse1(out var c) ? c.ToString() : null;

    private static IDisposable Budget(ref CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        ct = cts.Token;
        return cts;
    }

    private static MaxioBillingException Bad(string m) => new(400, m);
    private static MaxioBillingException NotFound(string m) => new(404, m);
    private static MaxioBillingException Conflict(string m) => new(409, m);
    private static MaxioBillingException Upstream(string m) => new(502, m);

    private static string StateText(Subscription s) => s.State?.Value.Replace('_', ' ') ?? "in an unknown state";

    private async Task<T> CallRaw<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw FromStatus(ex.StatusCode, null, ex); }
        catch (SdkException ex) { throw Translate(ex, write: false); }
    }

    private async Task<T> CallA<T, TErr>(Func<Task<T>> call, Func<TErr, string?> detail, bool write = false) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex)
        {
            string? text = null;
            try { text = detail(ex.Error); } catch (Exception) { /* detail is best effort */ }
            throw FromStatus(ex.StatusCode, text, ex);
        }
        catch (SdkException ex) { throw Translate(ex, write); }
    }

    private MaxioBillingException Translate(SdkException ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                var ok = (int)rde.StatusCode is >= 200 and < 300;
                _log.LogError(ex, "Maxio answered {Status} with a body that could not be read", (int)rde.StatusCode);
                return ok
                    ? new MaxioBillingException(502, "Billing provider returned a response that could not be processed.", ex) { OutcomeUnknown = write }
                    : FromStatus(rde.StatusCode, null, ex);
            case ApiException api:
                return FromStatus(api.StatusCode, null, ex);
            case SdkTimeoutException:
                _log.LogError(ex, "Maxio call timed out");
                return new MaxioBillingException(502, "Billing provider did not answer in time.", ex) { OutcomeUnknown = write };
            case SdkConnectionException:
                _log.LogError(ex, "Maxio could not be reached");
                return new MaxioBillingException(502, "Billing provider is unreachable.", ex) { OutcomeUnknown = write };
            default:   // includes AuthSchemeException: our credentials, not the caller's problem
                _log.LogError(ex, "Maxio credentials missing or not applicable");
                return new MaxioBillingException(502, "Billing provider is not available.", ex);
        }
    }

    private MaxioBillingException FromStatus(HttpStatusCode status, string? detail, Exception ex)
    {
        var code = (int)status;
        _log.LogWarning("Maxio answered {Status}: {Detail}", code, detail);
        return code switch
        {
            404 => new MaxioBillingException(404, "Not found at the billing provider.", ex),
            400 => new MaxioBillingException(400, detail ?? "The billing provider rejected the request.", ex),
            409 => new MaxioBillingException(409, detail ?? "The request conflicts with the current state.", ex),
            422 => new MaxioBillingException(422, detail ?? "The billing provider refused the request.", ex),
            401 or 403 => new MaxioBillingException(502, "Billing provider is not available.", ex),
            429 => new MaxioBillingException(503, "Billing provider is busy; try again shortly.", ex),
            _ => new MaxioBillingException(502, "Billing provider is not available.", ex)
        };
    }

    // ---- claims (claim -> SDK call -> release)

    private async Task<T> WithClaimAsync<T>(string key, string conflictMessage, Func<Task<T>> action)
    {
        if (!await TryClaimAsync(key)) throw Conflict(conflictMessage);
        try { return await action(); }
        finally { await ReleaseClaimAsync(key); }
    }

    private async Task<bool> TryClaimAsync(string key)
    {
        var claim = new MaxioClaim { Key = key };
        try
        {
            _db.MaxioClaims.Add(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;   // the store refused the second claim
            return false;
        }
    }

    private async Task ReleaseClaimAsync(string key)
    {
        try
        {
            var claim = await _db.MaxioClaims.FindAsync(new object[] { key }, CancellationToken.None);
            if (claim != null)
            {
                _db.MaxioClaims.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not release claim {Claim}", key);
        }
    }

    // ---- reads

    private async Task<Site> ReadSiteAsync(CancellationToken ct) =>
        (await CallRaw(() => _client.Sites.ReadSite(null, ct))).Site ?? throw Upstream("Maxio did not return the site.");

    private async Task<Subscription> ReadOwnedAsync(string user, int id, CancellationToken ct)
    {
        var sub = (await CallRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, null, ct))).Subscription;
        // Someone else's subscription is answered exactly like a missing one.
        if (sub == null || !string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw NotFound("Subscription not found.");
        return sub;
    }

    private async Task<Subscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await CallA<SubscriptionResponse, FindSubscriptionError>(
                () => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, null, ct), _ => null)).Subscription;
        }
        catch (MaxioBillingException) { return null; }
    }

    private async Task<Product?> TryReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try { return (await CallRaw(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, null, ct))).Product; }
        catch (MaxioBillingException) { return null; }
    }

    /// <summary>Runs a state write; when its outcome is unknown, re-reads the subscription to settle it.</summary>
    private async Task<SubscriptionDto> WriteStateAsync(int id, Func<Subscription, bool> landed, Func<Task<Subscription?>> write, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = await write();
        }
        catch (MaxioBillingException ex) when (ex.OutcomeUnknown)
        {
            var reread = await CallRaw(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, null, ct));
            sub = reread.Subscription;
            if (sub == null || !landed(sub)) throw;
        }
        if (sub == null) throw Upstream("Maxio did not return the subscription.");
        _log.LogInformation("Maxio subscription {SubscriptionId} is now {State}", id, sub.State);
        return ToSubscription(sub);
    }

    private async Task<(List<Product> Items, bool Truncated)> OfferedProductsAsync(CancellationToken ct)
    {
        const int maxPages = 25;
        var items = new List<Product>();
        for (int page = 1; page <= maxPages; page++)
        {
            var pageNumber = page;
            var rows = await CallRaw(() => _client.Products.ListProducts(new ListProductsRequest { Page = pageNumber, PerPage = PAGE_SIZE }, null, ct));
            items.AddRange(rows.Select(r => r.Product).Where(p => p != null).Select(p => p!));
            if (rows.Count < PAGE_SIZE)
                return (Filter(items), false);
        }
        return (Filter(items), true);

        static List<Product> Filter(List<Product> all) =>
            all.Where(p => p.ArchivedAt == null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle)).ToList();
    }

    /// <summary>The handle must be one the plans list offers: it proves the plan exists at Maxio AND is one we offer.</summary>
    private async Task<Product> RequireOfferedAsync(string handle, CancellationToken ct)
    {
        var (items, _) = await OfferedProductsAsync(ct);
        return items.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))
               ?? throw Bad($"'{handle}' is not a plan that can be subscribed to.");
    }

    private async Task<int> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        var existing = await TryReadCustomerAsync(user, ct);
        if (existing != null) return existing.Value;

        if (!await TryClaimAsync($"cust:{user}"))
        {
            // Another request is creating this shopper's customer: wait for it instead of creating a second one.
            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(300, ct);
                existing = await TryReadCustomerAsync(user, ct);
                if (existing != null) return existing.Value;
            }
            throw Conflict("The shopper's billing account is being created; try again.");
        }

        try
        {
            existing = await TryReadCustomerAsync(user, ct);
            if (existing != null) return existing.Value;

            var appUser = await _users.FindByNameAsync(user);
            var email = appUser?.Email ?? (user.Contains('@') ? user : null);
            if (string.IsNullOrWhiteSpace(email)) throw Bad("The signed-in user has no email address, which billing needs.");
            var local = email.Split('@')[0];

            try
            {
                var created = await CallA<CustomerResponse, CreateCustomerError>(
                    () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = user }
                        }
                    }, NoRetry, ct), ListDetail, write: true);
                return created.Customer?.Id ?? throw Upstream("Maxio did not return the new customer.");
            }
            catch (MaxioBillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
            {
                existing = await TryReadCustomerAsync(user, ct);   // settle: did it land / was it created concurrently?
                if (existing != null) return existing.Value;
                throw;
            }
        }
        finally { await ReleaseClaimAsync($"cust:{user}"); }
    }

    private async Task<int?> TryReadCustomerAsync(string reference, CancellationToken ct)
    {
        try { return (await CallRaw(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, null, ct))).Customer?.Id; }
        catch (MaxioBillingException ex) when (ex.StatusCode == 404) { return null; }
    }

    private async Task<ProductFamily> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = $"eshop-brand-{brand.Id}";
        var found = await FindFamilyAsync(brand, handle, ct);
        if (found != null) return found;

        if (!await TryClaimAsync($"family:{brand.Id}"))
        {
            for (int i = 0; i < 10; i++)   // someone else is creating it: reuse theirs
            {
                await Task.Delay(300, ct);
                found = await FindFamilyAsync(brand, handle, ct);
                if (found != null) return found;
            }
            throw Conflict("The brand's product family is being created; try again.");
        }
        try
        {
            found = await FindFamilyAsync(brand, handle, ct);
            if (found != null) return found;
            try
            {
                var created = (await CallA<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } }
                    }, NoRetry, ct), ListDetail, write: true)).ProductFamily;
                if (created?.Id == null) throw Upstream("Maxio did not return the new product family.");
                return created;
            }
            catch (MaxioBillingException ex) when (ex.OutcomeUnknown)
            {
                found = await FindFamilyAsync(brand, handle, ct);
                if (found != null) return found;
                throw;
            }
        }
        finally { await ReleaseClaimAsync($"family:{brand.Id}"); }
    }

    private async Task<ProductFamily?> FindFamilyAsync(CatalogBrand brand, string handle, CancellationToken ct)
    {
        var all = (await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), null, ct)))
            .Select(f => f.ProductFamily).Where(f => f?.Id != null && f.ArchivedAt == null).ToList();
        return all.FirstOrDefault(f => f!.Handle == handle)
               ?? all.FirstOrDefault(f => string.Equals(f!.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));
    }

    // ---- paid

    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.SoftFailure)
            return false;
        if (sub.BalanceInCents == null) throw Upstream("The billing provider did not say what is owed on this subscription.");
        if (sub.BalanceInCents > 0) return false;

        var site = await ReadSiteAsync(ct);
        if (site.RelationshipInvoicingEnabled == true && sub.Id != null)
        {
            const int maxPages = 10;
            for (int page = 1; page <= maxPages; page++)
            {
                var pageNumber = page;
                var response = await CallRaw(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = pageNumber,
                    PerPage = PAGE_SIZE
                }, null, ct));
                if (response.Invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0))
                    return false;
                if (response.Invoices.Count < PAGE_SIZE) return true;
            }
            throw Upstream("Too many open invoices to tell whether this subscription is paid.");
        }
        return true;
    }

    // ---- mapping

    private static SubscriptionDto ToSubscription(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanId = s.Product?.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        BalanceInCents = s.BalanceInCents,
        NextBillingAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt
    };

    private static PlanDto ToPlan(Product p, IReadOnlyList<CatalogBrand> brands)
    {
        var family = p.ProductFamily;
        var brand = brands.FirstOrDefault(b => family?.Handle == $"eshop-brand-{b.Id}")
                    ?? brands.FirstOrDefault(b => string.Equals(b.Brand, family?.Name, StringComparison.OrdinalIgnoreCase));
        return new PlanDto
        {
            Id = p.Id ?? 0,
            Handle = p.Handle ?? "",
            Name = p.Name ?? "",
            Description = p.Description,
            PriceInCents = p.PriceInCents ?? 0,
            Price = (p.PriceInCents ?? 0) / 100m,
            Interval = p.Interval,
            IntervalUnit = p.IntervalUnit?.Value,
            BrandId = brand?.Id,
            Brand = brand?.Brand
        };
    }

    private static decimal ParseQuantity(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }
}
