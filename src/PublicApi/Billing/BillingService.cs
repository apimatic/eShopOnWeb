using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record).
/// Plans are Maxio products; each catalog brand is a Maxio product family; each shopper is a Maxio
/// customer whose reference is the shopper's user name from the JWT.
/// </summary>
public class BillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 500;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands)
    {
        _client = client;
        _brands = brands;
    }

    // ---------------------------------------------------------------- plans

    /// <summary>The plans a shopper can subscribe to: every product Maxio offers that is not archived and has a handle to subscribe by.</summary>
    public async Task<List<PlanDto>> ListPlansAsync(CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        try
        {
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var batch = await _client.Products.ListProducts(
                    new ListProductsRequest { Page = page, PerPage = PAGE_SIZE, IncludeArchived = false }, null, ct);
                plans.AddRange(batch.Where(p => p.Product.ArchivedAt == null && !string.IsNullOrEmpty(p.Product.Handle)).Select(p => ToPlan(p.Product)));
                if (batch.Count < PAGE_SIZE) break;
            }
        }
        catch (SdkException ex)
        {
            throw BillingException.FromMaxio(ex, "Listing plans");
        }
        return plans;
    }

    private async Task<PlanDto> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw BillingException.BadRequest("planHandle is required.");
        var plan = (await ListPlansAsync(ct)).FirstOrDefault(p =>
            string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        return plan ?? throw BillingException.NotFound($"Plan '{handle}' is not a plan you can subscribe to.");
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? "",
        Name = p.Name ?? "",
        Description = p.Description,
        Brand = p.ProductFamily?.Name,
        PriceInCents = p.PriceInCents ?? 0,
        Price = (p.PriceInCents ?? 0) / 100m,
        Interval = p.Interval ?? 0,
        IntervalUnit = p.IntervalUnit?.ToString(),
    };

    // -------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlanAsync(planHandle, ct);
        var customerId = await EnsureCustomerAsync(userName, ct);
        try
        {
            var created = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customerId,
                        // No card details: the shopper is invoiced.
                        PaymentCollectionMethod = CollectionMethod.Remittance,
                    }
                }
            }, null, ct);
            return ToSubscriptionDto(created.Subscription!);
        }
        catch (SdkException ex)
        {
            throw BillingException.FromMaxio(ex, "Subscribing");
        }
    }

    public async Task<SubscriptionDto> GetAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        return ToSubscriptionDto(await LoadOwnedAsync(userName, subscriptionId, ct));
    }

    public Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct) =>
        ChangeAsync(userName, id, "Pausing", async sub =>
        {
            if (sub.State == SubscriptionState.OnHold) throw BillingException.Conflict("The subscription is already paused.");
            if (sub.NextAssessmentAt is { } next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                throw BillingException.Conflict("A subscription cannot be paused within 24 hours of its next billing date.");
            await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, null, ct);
        }, ct);

    public Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct) =>
        ChangeAsync(userName, id, "Resuming", async sub =>
        {
            if (sub.State != SubscriptionState.OnHold) throw BillingException.Conflict("Only a paused subscription can be resumed.");
            await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, null, ct);
        }, ct);

    public Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct) =>
        ChangeAsync(userName, id, "Cancelling", async sub =>
        {
            if (sub.State == SubscriptionState.Canceled) throw BillingException.Conflict("The subscription is already cancelled.");
            await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions { CancellationMessage = "Cancelled by the shopper" } }
            }, null, ct);
        }, ct);

    public Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct) =>
        ChangeAsync(userName, id, "Restarting", async sub =>
        {
            if (sub.State != SubscriptionState.Canceled) throw BillingException.Conflict("Only a cancelled subscription can be restarted.");
            await _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, null, ct);
        }, ct);

    public async Task<SubscriptionDto> SwitchPlanAsync(string userName, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlanAsync(planHandle, ct);
        return await ChangeAsync(userName, id, "Switching plan", async sub =>
        {
            if (sub.Product?.Id == plan.Id) throw BillingException.Conflict("The subscription is already on that plan.");
            // Migration (prorated, charged now) needs an active or trialing subscription; any other state,
            // including cancelled, changes the product directly.
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                    }
                }, null, ct);
                return;
            }
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, null, ct);
        }, ct);
    }

    public async Task<UsageDto> GetUsageAsync(string userName, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required, formatted YYYY-MM-DD.");
        await LoadOwnedAsync(userName, id, ct);

        var result = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        try
        {
            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, null, ct);
            var metered = components.Select(r => r.Component)
                .Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null);
            foreach (var c in metered)
            {
                var entry = new ComponentUsageDto { ComponentId = c!.ComponentId!.Value, ComponentName = c.Name, UnitName = c.UnitName };
                // since_date/until_date are midnights in the site's time zone, and until is the day after the
                // last day wanted. Fetch a day either side, then keep what was recorded on the picked local day.
                var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                for (var page = 1; page <= MAX_PAGES; page++)
                {
                    var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c.ComponentId.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PAGE_SIZE,
                    }, null, ct);
                    foreach (var u in batch.Select(b => b.Usage))
                    {
                        if (u.CreatedAt is not { } at || DateOnly.FromDateTime(at.DateTime) != day) continue;
                        entry.Entries.Add(new UsageEntryDto { Id = u.Id, Memo = u.Memo, RecordedAt = at, Quantity = QuantityOf(u) });
                    }
                    if (batch.Count < PAGE_SIZE) break;
                }
                entry.Quantity = entry.Entries.Sum(e => e.Quantity);
                result.Components.Add(entry);
            }
        }
        catch (SdkException ex)
        {
            throw BillingException.FromMaxio(ex, "Reading usage");
        }
        result.TotalQuantity = result.Components.Sum(c => c.Quantity);
        return result;
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw BillingException.BadRequest("name is required.");
        if (request.MonthlyPrice is not { } price || price < 0 || decimal.Round(price, 2) != price)
            throw BillingException.BadRequest("monthlyPrice is required: a non-negative amount with at most 2 decimals.");
        if (request.BrandId is not { } brandId) throw BillingException.BadRequest("brandId is required.");
        var brand = await _brands.GetByIdAsync(brandId, ct)
            ?? throw BillingException.BadRequest($"brandId {brandId} is not a brand in the catalog.");

        try
        {
            var familyId = await EnsureFamilyAsync(brand, ct);
            var created = await _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = request.Name.Trim(),
                        Handle = SlugOf(request.Name),
                        Description = string.IsNullOrWhiteSpace(request.Description) ? request.Name.Trim() : request.Description,
                        PriceInCents = (long)(price * 100),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                    }
                }
            }, null, ct);
            return ToPlan(created.Product);
        }
        catch (SdkException ex)
        {
            throw BillingException.FromMaxio(ex, "Creating the plan");
        }
    }

    /// <summary>Maxio assigns no handle by itself, and shoppers subscribe by handle.</summary>
    private static string SlugOf(string name)
    {
        var slug = System.Text.RegularExpressions.Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 60) slug = slug[..60].Trim('-');
        return slug.Length > 0 ? slug : $"plan-{Guid.NewGuid():N}"[..13];
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = $"brand-{brand.Id}";
        var existing = await FindFamilyAsync(handle, ct);
        if (existing != null) return existing.Value;
        try
        {
            var created = await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                }
            }, null, ct);
            return created.ProductFamily!.Id!.Value;
        }
        catch (ApiException)
        {
            // A concurrent request may have created it first.
            var raced = await FindFamilyAsync(handle, ct);
            if (raced != null) return raced.Value;
            throw;
        }
    }

    private async Task<int?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), null, ct);
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3) throw BillingException.BadRequest("currency must be a 3-letter ISO code.");
        if (request.Price is not { } price || price <= 0) throw BillingException.BadRequest("price must be greater than zero.");
        // The SDK's currency price is a whole number (CreateProductCurrencyPrice.Price: int); never truncate silently.
        if (price != decimal.Truncate(price)) throw BillingException.BadRequest("price must be a whole number of the currency's units.");
        try
        {
            var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, null, ct)).Product;
            if (product.ArchivedAt != null) throw BillingException.Conflict("The plan is archived.");
            var pricePointId = product.DefaultProductPricePointId
                ?? throw BillingException.Conflict("The plan has no price point to price.");
            var response = await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[]
                    {
                        new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }
                    }
                }
            }, null, ct);
            var created = response.CurrencyPrices.FirstOrDefault(c => c.Currency == currency);
            return new CurrencyPriceDto
            {
                PlanId = planId,
                Currency = currency,
                Price = (decimal)(created?.Price ?? (double)price),
                FormattedPrice = created?.FormattedPrice
            };
        }
        catch (SdkException ex)
        {
            throw BillingException.FromMaxio(ex, "Pricing the plan");
        }
    }

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required, formatted YYYY-MM-DD.");
        var sub = await ReadAsync(id, ct);
        if (sub.NextAssessmentAt is not { } current || (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing))
            throw BillingException.Conflict("Only an active or trialing subscription has a next billing date to change.");
        // Noon in the site's own offset (taken from the subscription's current billing timestamp), so the
        // instant lands on the requested calendar date in the site's time zone.
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), current.Offset);
        if (at <= DateTimeOffset.UtcNow) throw BillingException.BadRequest("The next billing date must be in the future.");
        try
        {
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, null, ct);
        }
        catch (SdkException ex)
        {
            throw BillingException.FromMaxio(ex, "Setting the next billing date");
        }
        return ToSubscriptionDto(await ReadAsync(id, ct));
    }

    // -------------------------------------------------------------- helpers

    private async Task<SubscriptionDto> ChangeAsync(string userName, int id, string action,
        Func<Subscription, Task> change, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(userName, id, ct);
        try
        {
            await change(sub);
        }
        catch (SdkException ex)
        {
            throw BillingException.FromMaxio(ex, action);
        }
        return ToSubscriptionDto(await ReadAsync(id, ct));
    }

    private async Task<Subscription> ReadAsync(int id, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, null, ct);
            return response.Subscription ?? throw BillingException.NotFound("Subscription not found.");
        }
        catch (SdkException ex)
        {
            throw BillingException.FromMaxio(ex, "Reading the subscription");
        }
    }

    /// <summary>Reads a subscription only if it belongs to the caller; anyone else's is reported as not found.</summary>
    private async Task<Subscription> LoadOwnedAsync(string userName, int id, CancellationToken ct)
    {
        var sub = await ReadAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, userName, StringComparison.Ordinal))
            throw BillingException.NotFound("Subscription not found.");
        return sub;
    }

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        try
        {
            return await FindCustomerAsync(userName, ct) ?? await CreateCustomerAsync(userName, ct);
        }
        catch (SdkException ex)
        {
            throw BillingException.FromMaxio(ex, "Preparing the customer");
        }
    }

    private async Task<int?> FindCustomerAsync(string userName, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userName }, null, ct);
            return found.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<int> CreateCustomerAsync(string userName, CancellationToken ct)
    {
        var at = userName.IndexOf('@');
        var local = at > 0 ? userName[..at] : userName;
        try
        {
            var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = local,
                        LastName = "Shopper",
                        Email = at > 0 ? userName : $"{local}@example.invalid",
                        Reference = userName,
                    }
                }
            }, null, ct);
            return created.Customer.Id!.Value;
        }
        catch (ApiException)
        {
            // A concurrent first request may have created the customer already.
            var raced = await FindCustomerAsync(userName, ct);
            if (raced != null) return raced.Value;
            throw;
        }
    }

    private static SubscriptionDto ToSubscriptionDto(Subscription s)
    {
        var balance = s.BalanceInCents ?? 0;
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.ToString(),
            Paid = balance <= 0,
            BalanceInCents = balance,
            Balance = balance / 100m,
            Plan = s.Product == null ? null : ToPlan(s.Product),
            NextBillingAt = s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing ? s.NextAssessmentAt : null,
            CanceledAt = s.CanceledAt,
            CreatedAt = s.CreatedAt,
        };
    }
}
