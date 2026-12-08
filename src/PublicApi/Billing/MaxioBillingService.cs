using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The shop's billing operations, carried out against Maxio through the Maxio SDK. Maxio is the system of record:
/// every state is read from Maxio, never kept here (the shop keeps only write claims and the plan-to-brand link).
/// </summary>
public partial class MaxioBillingService
{
    private const string FAMILY_HANDLE = "eshop-plans";
    private const int PER_PAGE = 200;
    private const int PRODUCT_PAGE_CAP = 25;
    private const int INVOICE_PAGE_CAP = 10;
    private const int USAGE_PAGE_CAP = 25;
    private const int SUBSCRIPTION_PAGE_CAP = 10;
    private const int PRICE_POINT_PAGE_CAP = 5;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleClaimAfter = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        using var budget = Budget(ct);
        var (products, complete) = await ListOfferedProductsAsync(budget.Token);
        var brands = await _db.PlanBrands.AsNoTracking().ToDictionaryAsync(p => p.MaxioProductId, p => p.CatalogBrandId, budget.Token);
        return new PlanListDto
        {
            Complete = complete,
            Plans = products.Select(p => ToPlan(p, brands.TryGetValue(p.Id ?? 0, out var b) ? b : null)).ToList()
        };
    }

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan needs a name.");
        var cents = ToCents(monthlyPrice, "monthlyPrice");
        if (cents <= 0) throw new BillingException(400, "The monthly price must be greater than zero.");
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        using var budget = Budget(ct);
        var token = budget.Token;
        if (!await _db.CatalogBrands.AnyAsync(b => b.Id == brandId, token))
        {
            throw new BillingException(400, $"Brand {brandId} is not a brand in the shop's catalog.");
        }

        var claimKey = $"plan:{handle}";
        await ClaimAsync(claimKey, token);
        var outcome = ClaimOutcome.Released;
        try
        {
            var existing = await TryReadProductByHandleAsync(handle, token);
            if (existing == null)
            {
                var family = await FindOrCreateFamilyAsync(token);
                try
                {
                    existing = (await CallA<ProductResponse, CreateProductError>(
                        t => _client.Products.CreateProduct(new R.Products.CreateProductRequest
                        {
                            ProductFamilyId = family.ToString(CultureInfo.InvariantCulture),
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
                                }
                            }
                        }, cancellationToken: t),
                        e => Er(e.TryGetErrorListResponse1(out var b), b),
                        token)).Product;
                }
                catch (BillingException ex) when (ex.StatusCode == 503 || ex.StatusCode == 504)
                {
                    // The write may have landed: settle it by re-reading the product by the handle we set.
                    existing = await TryReadProductByHandleAsync(handle, token);
                    if (existing == null) { outcome = ClaimOutcome.Unknown; throw; }
                }
            }
            else if (await _db.PlanBrands.AnyAsync(p => p.MaxioProductId == existing.Id, token))
            {
                throw new BillingException(409, $"A plan with handle '{handle}' already exists.");
            }

            if (existing == null || existing.Id == null) throw new BillingException(502, "Maxio did not return the new plan.");
            _db.PlanBrands.Add(new PlanBrand { MaxioProductId = existing.Id.Value, CatalogBrandId = brandId });
            await _db.SaveChangesAsync(token);
            return ToPlan(existing, brandId);
        }
        finally
        {
            await ReleaseAsync(claimKey, outcome);
        }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
        {
            throw new BillingException(400, "The currency must be a three-letter ISO 4217 code.");
        }
        currency = currency.Trim().ToUpperInvariant();
        // The SDK's currency price member is a whole number (major units), so a fractional price cannot be sent.
        if (price <= 0 || price != decimal.Truncate(price) || price > int.MaxValue)
        {
            throw new BillingException(400, "The price must be a positive whole amount in the currency's major units (Maxio takes currency prices as whole numbers).");
        }

        using var budget = Budget(ct);
        var token = budget.Token;
        var product = (await ReadProductOrNullAsync(planId, token))?.Product;
        if (product == null || product.ArchivedAt != null) throw new BillingException(404, $"Plan {planId} was not found.");
        var (offered, complete) = await ListOfferedProductsAsync(token);
        if (offered.All(p => p.Id != planId))
        {
            throw complete ? new BillingException(404, $"Plan {planId} was not found.") : new BillingException(502, "Could not verify the plan against Maxio.");
        }

        var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), token)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(400, $"{currency} is the site's own currency; the plan's price is already in it.");
        }
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
        {
            throw new BillingException(422, $"{currency} is not enabled as a currency on the billing site.");
        }

        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "Maxio did not return the plan's default price point.");
        var points = await ListPricePointsAsync(planId, token);
        var point = points.FirstOrDefault(p => p.Id == pricePointId) ?? throw new BillingException(502, "Maxio did not return the plan's default price point.");
        if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
        {
            throw new BillingException(422, "The plan's price point has a trial or initial charge; its currency prices cannot be set with the baseline price alone.");
        }

        var claimKey = $"currency:{planId}:{currency}";
        await ClaimAsync(claimKey, token);
        var outcome = ClaimOutcome.Released;
        try
        {
            CurrencyPrice? result;
            try
            {
                var response = await CallA<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    t => _client.ProductPricePoints.CreateProductCurrencyPrices(new R.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, cancellationToken: t),
                    e => e.TryGetErrorArrayMapResponse1(out var b) && b.Errors != null
                        ? string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {kv.Value}")) : null,
                    token);
                result = response.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            }
            catch (BillingException ex) when (ex.StatusCode == 503 || ex.StatusCode == 504)
            {
                // The write may have landed: re-read the price point's currency prices.
                var reread = await ListPricePointsAsync(planId, token);
                result = reread.FirstOrDefault(p => p.Id == pricePointId)?.CurrencyPrices?
                    .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (result == null) { outcome = ClaimOutcome.Unknown; throw; }
            }

            if (result == null) throw new BillingException(502, "Maxio did not return the new currency price.");
            return new CurrencyPriceDto
            {
                PlanId = planId,
                Currency = currency,
                Price = result.Price.HasValue ? (decimal)result.Price.Value : price,
                FormattedPrice = result.FormattedPrice,
            };
        }
        finally
        {
            await ReleaseAsync(claimKey, outcome);
        }
    }

    // ---------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "A plan handle is required.");
        planHandle = planHandle.Trim();

        using var budget = Budget(ct);
        var token = budget.Token;
        var (offered, complete) = await ListOfferedProductsAsync(token);
        if (offered.All(p => p.Handle != planHandle))
        {
            throw complete ? new BillingException(404, $"There is no plan '{planHandle}' to subscribe to.") : new BillingException(502, "Could not verify the plan against Maxio.");
        }

        var claimKey = $"subscribe:{user}:{planHandle}";
        await ClaimAsync(claimKey, token);
        var outcome = ClaimOutcome.Released;
        try
        {
            var customerId = await FindOrCreateCustomerAsync(user, token);

            // A shopper may hold several plans, but not two live subscriptions to the same plan.
            var existing = await ListCustomerSubscriptionsAsync(customerId, token);
            if (existing.Any(s => s.Product?.Handle == planHandle && !IsEnded(s.State)))
            {
                throw new BillingException(409, $"You already have a subscription to '{planHandle}'.");
            }

            var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), token)).Site;
            // No card details: the invoice is sent for payment instead of charging a card on file.
            var collection = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = Guid.NewGuid().ToString("N");

            Subscription? created;
            try
            {
                created = (await CallA<SubscriptionResponse, CreateSubscriptionError>(
                    t => _client.Subscriptions.CreateSubscription(new R.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = collection,
                                Reference = reference,
                            }
                        }
                    }, cancellationToken: t),
                    e => Er(e.TryGetErrorListResponse1(out var b), b), token)).Subscription;
            }
            catch (BillingException ex) when (ex.StatusCode == 503 || ex.StatusCode == 504)
            {
                // The write may have landed: look it up by the reference we sent.
                created = await FindByReferenceAsync(reference, token);
                if (created == null) { outcome = ClaimOutcome.Unknown; throw; }
            }

            return ToSubscription(created ?? throw new BillingException(502, "Maxio did not return the subscription."));
        }
        finally
        {
            await ReleaseAsync(claimKey, outcome);
        }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string user, int subscriptionId, CancellationToken ct)
    {
        using var budget = Budget(ct);
        var sub = await ReadOwnedAsync(user, subscriptionId, budget.Token);
        var dto = ToSubscription(sub);
        dto.Paid = await IsPaidAsync(sub, budget.Token);
        return dto;
    }

    public Task<SubscriptionDto> PauseAsync(string user, int subscriptionId, CancellationToken ct) =>
        StatusChangeAsync(user, subscriptionId, "pause", ct,
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing
                ? null : $"Only an active subscription can be paused; this one is {s.State?.Value}.",
            (id, t) => CallA<SubscriptionResponse, PauseSubscriptionError>(
                x => _client.SubscriptionStatus.PauseSubscription(new R.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                e => Er(e.TryGetErrorListResponse1(out var b), b), t),
            s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> ResumeAsync(string user, int subscriptionId, CancellationToken ct) =>
        StatusChangeAsync(user, subscriptionId, "resume", ct,
            s => s.State == SubscriptionState.OnHold ? null : $"Only a paused subscription can be resumed; this one is {s.State?.Value}.",
            (id, t) => CallA<SubscriptionResponse, ResumeSubscriptionError>(
                x => _client.SubscriptionStatus.ResumeSubscription(new R.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                e => Er(e.TryGetErrorListResponse1(out var b), b), t),
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing);

    public Task<SubscriptionDto> CancelAsync(string user, int subscriptionId, CancellationToken ct) =>
        StatusChangeAsync(user, subscriptionId, "cancel", ct,
            s => s.State == SubscriptionState.Canceled ? "This subscription is already cancelled." : null,
            (id, t) => CallA<SubscriptionResponse, CancelSubscriptionError>(
                x => _client.SubscriptionStatus.CancelSubscription(new R.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b)
                    ? (b.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null)
                    : null,
                t),
            s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> RestartAsync(string user, int subscriptionId, CancellationToken ct) =>
        StatusChangeAsync(user, subscriptionId, "restart", ct,
            s => s.State == SubscriptionState.Canceled ? null : $"Only a cancelled subscription can be restarted; this one is {s.State?.Value}.",
            (id, t) => ReactivateAsync(id, t),
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing);

    public async Task<SubscriptionDto> SwitchAsync(string user, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "A plan handle is required.");
        planHandle = planHandle.Trim();

        using var budget = Budget(ct);
        var token = budget.Token;
        var sub = await ReadOwnedAsync(user, subscriptionId, token);
        var (offered, complete) = await ListOfferedProductsAsync(token);
        if (offered.All(p => p.Handle != planHandle))
        {
            throw complete ? new BillingException(404, $"There is no plan '{planHandle}' to switch to.") : new BillingException(502, "Could not verify the plan against Maxio.");
        }

        var canceled = sub.State == SubscriptionState.Canceled;
        if (sub.Product?.Handle == planHandle && !canceled)
        {
            throw new BillingException(409, $"The subscription is already on '{planHandle}'.");
        }
        if (!canceled && sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
        {
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} cannot be switched to another plan.");
        }

        var claimKey = $"switch:{subscriptionId}";
        await ClaimAsync(claimKey, token);
        var outcome = ClaimOutcome.Released;
        try
        {
            try
            {
                if (canceled)
                {
                    // Change the plan on the cancelled subscription, then reactivate it so that it is live on the new plan.
                    if (sub.Product?.Handle != planHandle)
                    {
                        await CallA<SubscriptionResponse, UpdateSubscriptionError>(
                            t => _client.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                            {
                                SubscriptionId = subscriptionId,
                                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } }
                            }, cancellationToken: t),
                            e => Er(e.TryGetErrorListResponse1(out var b), b), token);
                    }
                    await ReactivateAsync(subscriptionId, token);
                }
                else
                {
                    await CallA<SubscriptionResponse, MigrateSubscriptionProductError>(
                        t => _client.SubscriptionProducts.MigrateSubscriptionProduct(new R.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle }
                            }
                        }, cancellationToken: t),
                        e => Er(e.TryGetErrorListResponse1(out var b), b), token);
                }
            }
            catch (BillingException ex) when (ex.StatusCode == 503 || ex.StatusCode == 504)
            {
                // Settled below by reading the subscription.
                _logger.LogWarning("Switch of subscription {Id} had an unknown outcome; re-reading it.", subscriptionId);
            }
            catch (BillingException ex) when (canceled)
            {
                // A step after the first failed: say where the subscription stands instead of claiming success.
                var now = await TryReadSubscriptionAsync(subscriptionId, token);
                if (now?.Product?.Handle == planHandle && now.State == SubscriptionState.Canceled)
                {
                    throw new BillingException(ex.StatusCode, $"The subscription was moved to '{planHandle}' but could not be restarted: {ex.Message}", ex);
                }
                throw;
            }

            var after = await TryReadSubscriptionAsync(subscriptionId, token);
            if (after?.Product?.Handle == planHandle && (after.State == SubscriptionState.Active || after.State == SubscriptionState.Trialing))
            {
                return ToSubscription(after);
            }
            outcome = ClaimOutcome.Unknown;
            throw new BillingException(502, $"Maxio did not confirm the subscription is active on '{planHandle}'. It is {after?.State?.Value ?? "unknown"} on '{after?.Product?.Handle}'.");
        }
        finally
        {
            await ReleaseAsync(claimKey, outcome);
        }
    }

    public async Task<UsageDto> GetUsageAsync(string user, int subscriptionId, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "The date must be a real calendar date in the form YYYY-MM-DD.");
        }

        using var budget = Budget(ct);
        var token = budget.Token;
        await ReadOwnedAsync(user, subscriptionId, token);

        // since_date / until_date are midnights and the site's time zone is not exposed, so ask for a wider window
        // and keep the records whose own timestamp (returned in the site's offset) falls on the requested day.
        var since = new DateTimeOffset(DateTime.SpecifyKind(day.AddDays(-1), DateTimeKind.Utc));
        var until = new DateTimeOffset(DateTime.SpecifyKind(day.AddDays(2), DateTimeKind.Utc));

        var components = await Call(t => _client.SubscriptionComponents.ListSubscriptionComponents(
            new R.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: t), token);

        var result = new UsageDto { SubscriptionId = subscriptionId, Date = date! };
        foreach (var item in components.Select(c => c.Component).Where(c => c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null))
        {
            var entry = new ComponentUsageDto { ComponentId = item.ComponentId!.Value, Name = item.Name, UnitName = item.UnitName };
            for (var page = 1; ; page++)
            {
                if (page > USAGE_PAGE_CAP) { entry.Complete = false; break; }
                var currentPage = page;
                var usages = await Call(t => _client.SubscriptionComponents.ListUsages(new R.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = subscriptionId,
                    ComponentId = entry.ComponentId,
                    SinceDate = since,
                    UntilDate = until,
                    Page = currentPage,
                    PerPage = PER_PAGE,
                }, cancellationToken: t), token);
                foreach (var u in usages.Select(x => x.Usage).Where(u => u.CreatedAt != null && u.CreatedAt.Value.Date == day.Date))
                {
                    entry.Usages.Add(new UsageEntryDto
                    {
                        Id = u.Id,
                        RecordedAt = u.CreatedAt,
                        Quantity = QuantityOf(u),
                        OverageQuantity = u.OverageQuantity,
                        Memo = u.Memo,
                    });
                }
                if (usages.Count < PER_PAGE) break;
            }
            entry.TotalQuantity = entry.Usages.Sum(u => u.Quantity);
            result.Components.Add(entry);
        }
        result.Complete = result.Components.All(c => c.Complete);
        return result;
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int subscriptionId, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "The date must be a real calendar date in the form YYYY-MM-DD.");
        }
        if (day.Date <= DateTime.UtcNow.Date) throw new BillingException(400, "The next billing date must be in the future.");

        using var budget = Budget(ct);
        var token = budget.Token;
        var sub = await TryReadSubscriptionAsync(subscriptionId, token) ?? throw new BillingException(404, $"Subscription {subscriptionId} was not found.");
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
        {
            throw new BillingException(409, $"The next billing date of a subscription that is {sub.State?.Value} cannot be set.");
        }
        if (!string.IsNullOrEmpty(sub.SnapDay))
        {
            throw new BillingException(409, "This subscription bills on a fixed day of the month (snap day); its next billing date cannot be set directly.");
        }

        // Noon in the site's own offset, so the date does not slip across a day boundary.
        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var nextBillingAt = new DateTimeOffset(day.Date.AddHours(12), offset);

        var claimKey = $"nextbilling:{subscriptionId}";
        await ClaimAsync(claimKey, token);
        var outcome = ClaimOutcome.Released;
        try
        {
            try
            {
                await CallA<SubscriptionResponse, UpdateSubscriptionError>(
                    t => _client.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = nextBillingAt } }
                    }, cancellationToken: t),
                    e => Er(e.TryGetErrorListResponse1(out var b), b), token);
            }
            catch (BillingException ex) when (ex.StatusCode == 503 || ex.StatusCode == 504)
            {
                _logger.LogWarning("Next billing date of subscription {Id} had an unknown outcome; re-reading it.", subscriptionId);
            }

            var after = await TryReadSubscriptionAsync(subscriptionId, token);
            if (after != null && (after.NextAssessmentAt?.Date == day.Date || after.CurrentPeriodEndsAt?.Date == day.Date))
            {
                return ToSubscription(after);
            }
            outcome = ClaimOutcome.Unknown;
            throw new BillingException(502, "Maxio did not confirm the new billing date.");
        }
        finally
        {
            await ReleaseAsync(claimKey, outcome);
        }
    }

    // ---------------------------------------------------- shared write shape

    private async Task<SubscriptionDto> StatusChangeAsync(
        string user, int subscriptionId, string action, CancellationToken ct,
        Func<Subscription, string?> refusal,
        Func<int, CancellationToken, Task<SubscriptionResponse>> write,
        Func<Subscription, bool> settled)
    {
        using var budget = Budget(ct);
        var token = budget.Token;
        var sub = await ReadOwnedAsync(user, subscriptionId, token);
        var why = refusal(sub);
        if (why != null) throw new BillingException(409, why);

        var claimKey = $"{action}:{subscriptionId}";
        await ClaimAsync(claimKey, token);
        var outcome = ClaimOutcome.Released;
        try
        {
            try
            {
                return ToSubscription((await write(subscriptionId, token)).Subscription);
            }
            catch (BillingException ex) when (ex.StatusCode is 503 or 504 or 422 or 502)
            {
                // The write may have landed (or a retried call found it already done): settle by reading Maxio.
                var after = await TryReadSubscriptionAsync(subscriptionId, token);
                if (after != null && settled(after)) return ToSubscription(after);
                if (ex.StatusCode is 503 or 504) outcome = ClaimOutcome.Unknown;
                throw;
            }
        }
        finally
        {
            await ReleaseAsync(claimKey, outcome);
        }
    }

    private Task<SubscriptionResponse> ReactivateAsync(int subscriptionId, CancellationToken token) =>
        CallA<SubscriptionResponse, ReactivateSubscriptionError>(
            t => _client.SubscriptionStatus.ReactivateSubscription(new R.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new ReactivateSubscriptionRequest
                {
                    Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true),
                    PreserveBalance = true,
                }
            }, cancellationToken: t),
            e => Er(e.TryGetErrorListResponse1(out var b), b), token);
}
