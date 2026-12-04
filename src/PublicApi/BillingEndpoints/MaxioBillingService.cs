using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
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
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using ApiSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record). Every refusal is a
/// <see cref="BillingException"/> carrying a 4xx (or 5xx when Maxio is unavailable) and a reason.
/// </summary>
public class MaxioBillingService : IDisposable
{
    private const string CUSTOMER_REFERENCE_PREFIX = "eshop:";
    private const string BRAND_FAMILY_PREFIX = "eshop-brand-";
    private const int MAX_PAGES = 25;
    private const int PAGE_SIZE = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(40);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly CancellationTokenSource _budget;
    private readonly CancellationToken _requestAborted;
    private CancellationToken Ct => _budget.Token;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, IHttpContextAccessor http, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
        _requestAborted = http.HttpContext?.RequestAborted ?? CancellationToken.None;
        // one budget for the whole request, however many Maxio calls (and retries) it makes
        _budget = CancellationTokenSource.CreateLinkedTokenSource(_requestAborted);
        _budget.CancelAfter(CallBudget);
    }

    public void Dispose() => _budget.Dispose();

    // ------------------------------------------------------------------ 1. plans

    public async Task<PlanListResponse> ListPlansAsync()
    {
        var (products, truncated) = await ListOfferedProductsAsync();
        return new PlanListResponse(products.Select(ToPlanDto).ToList(), truncated);
    }

    private async Task<(List<Product> Products, bool Truncated)> ListOfferedProductsAsync()
    {
        var all = new List<Product>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) { truncated = true; break; }
            var batch = await Call(() => _client.Products.ListProducts(
                new ListProductsRequest { IncludeArchived = false, Page = page, PerPage = PAGE_SIZE }, cancellationToken: Ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => p != null)!);
            if (batch.Count < PAGE_SIZE) break;
        }

        // Every live (not archived) plan can be taken without card details: the subscription is billed by invoice/remittance,
        // which Maxio accepts even on plans flagged require_credit_card (verified against the sandbox).
        return (all.Where(p => p.ArchivedAt == null).ToList(), truncated);
    }

    private async Task<Product> RequireOfferedPlanAsync(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var (products, truncated) = await ListOfferedProductsAsync();
        var product = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (product != null) return product;
        if (truncated)
            throw new BillingException(409, "The plan catalog is too large to verify the plan; try again later.");
        throw new BillingException(404, $"Plan '{handle}' is not one of the plans on offer.");
    }

    // ------------------------------------------------------------------ 2. subscribe

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal principal, string? planHandle)
    {
        var name = RequireUserName(principal);
        var reference = CUSTOMER_REFERENCE_PREFIX + name;
        var product = await RequireOfferedPlanAsync(planHandle);

        var claimKey = $"subscribe:{reference}:{product.Id}";
        if (!await TryClaimAsync(claimKey))
            throw new BillingException(409, "A subscription to this plan is already being created for this account.");

        var started = DateTimeOffset.UtcNow;
        try
        {
            // collection method follows the site's architecture; never `automatic` (that needs a card)
            var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: Ct))).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var customerId = await FindCustomerIdAsync(reference);
            var create = new CreateSubscription
            {
                ProductHandle = product.Handle,
                ProductPricePointId = product.DefaultProductPricePointId,
                PaymentCollectionMethod = method,
                NetTerms = "0",
            };
            if (customerId != null)
            {
                create = create with { CustomerReference = reference };
            }
            else
            {
                var user = await _users.FindByNameAsync(name);
                if (user == null || string.IsNullOrWhiteSpace(user.Email))
                    throw new BillingException(422, "Your account has no e-mail address, so a subscription cannot be created.");
                create = create with
                {
                    CustomerAttributes = new CustomerAttributes
                    {
                        Reference = reference,
                        Email = user.Email,
                        FirstName = name.Split('@')[0],
                        LastName = "eShop shopper",
                    }
                };
            }

            ApiSubscription? created;
            try
            {
                created = (await Call(() => _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = create } },
                    cancellationToken: Ct))).Subscription;
            }
            catch (BillingException ex) when (ex.StatusCode >= 500 && ex.InnerException is SdkConnectionException or ResponseDeserializationException)
            {
                // unknown outcome: the write may have landed. Settle it by re-reading the customer's subscriptions.
                created = await FindCreatedSubscriptionAsync(reference, product, started);
                if (created == null) throw;
            }

            if (created?.Id == null) throw new BillingException(502, "The billing provider did not return the new subscription.");
            _logger.LogInformation("Subscribed {Reference} to plan {Plan} as subscription {Id}", reference, product.Handle, created.Id);
            return ToDto(created);
        }
        finally
        {
            await ReleaseClaimAsync(claimKey);
        }
    }

    private async Task<ApiSubscription?> FindCreatedSubscriptionAsync(string reference, Product product, DateTimeOffset since)
    {
        try
        {
            var customerId = await FindCustomerIdAsync(reference);
            if (customerId == null) return null;
            var subs = await Call(() => _client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, cancellationToken: Ct));
            return subs.Select(s => s.Subscription)
                .Where(s => s?.Product?.Id == product.Id && s!.CreatedAt >= since.AddMinutes(-1))
                .OrderByDescending(s => s!.CreatedAt).FirstOrDefault();
        }
        catch (BillingException) { return null; }
    }

    private async Task<int?> FindCustomerIdAsync(string reference)
    {
        try
        {
            var response = await Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: Ct));
            return response.Customer?.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ 3. subscription page

    public async Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal principal, int subscriptionId)
        => ToDto(await ReadOwnedAsync(principal, subscriptionId));

    // ------------------------------------------------------------------ 4/5. pause, resume, cancel, restart

    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal principal, int subscriptionId)
    {
        var sub = await ReadOwnedAsync(principal, subscriptionId);
        if (Is(sub, SubscriptionState.OnHold)) throw new BillingException(409, "The subscription is already paused.");
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription that is {StateName(sub)} cannot be paused.");
        var result = await Settle(() => _client.SubscriptionStatus.PauseSubscription(
            new PauseSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: Ct),
            subscriptionId, s => Is(s, SubscriptionState.OnHold));
        return ToDto(result);
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal principal, int subscriptionId)
    {
        var sub = await ReadOwnedAsync(principal, subscriptionId);
        if (!Is(sub, SubscriptionState.OnHold))
            throw new BillingException(409, $"Only a paused subscription can be resumed; this one is {StateName(sub)}.");
        var result = await Settle(() => _client.SubscriptionStatus.ResumeSubscription(
            new ResumeSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: Ct),
            subscriptionId, s => !Is(s, SubscriptionState.OnHold));
        return ToDto(result);
    }

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal principal, int subscriptionId)
    {
        var sub = await ReadOwnedAsync(principal, subscriptionId);
        if (Is(sub, SubscriptionState.Canceled)) throw new BillingException(409, "The subscription is already canceled.");
        if (Is(sub, SubscriptionState.Expired, SubscriptionState.FailedToCreate))
            throw new BillingException(409, $"A subscription that is {StateName(sub)} cannot be canceled.");
        var result = await Settle(() => _client.SubscriptionStatus.CancelSubscription(
            new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: Ct),
            subscriptionId, s => Is(s, SubscriptionState.Canceled));
        return ToDto(result);
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal principal, int subscriptionId)
    {
        var sub = await ReadOwnedAsync(principal, subscriptionId);
        if (!Is(sub, SubscriptionState.Canceled))
            throw new BillingException(409, $"Only a canceled subscription can be restarted; this one is {StateName(sub)}.");
        var result = await Settle(() => _client.SubscriptionStatus.ReactivateSubscription(
            new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, cancellationToken: Ct),
            subscriptionId, s => !Is(s, SubscriptionState.Canceled));
        return ToDto(result);
    }

    // ------------------------------------------------------------------ 6. switch plan

    public async Task<SubscriptionDto> SwitchPlanAsync(ClaimsPrincipal principal, int subscriptionId, string? planHandle)
    {
        var sub = await ReadOwnedAsync(principal, subscriptionId);
        var target = await RequireOfferedPlanAsync(planHandle);
        if (sub.Product?.Id == target.Id)
            throw new BillingException(409, "The subscription is already on this plan.");

        bool OnTarget(ApiSubscription s) => s.Product?.Id == target.Id;
        ApiSubscription result;
        if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
        {
            result = await Settle(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration
                        {
                            ProductHandle = target.Handle,
                            ProductPricePointId = target.DefaultProductPricePointId,
                            PreservePeriod = true,
                        }
                    }
                }, cancellationToken: Ct), subscriptionId, OnTarget);
        }
        else if (Is(sub, SubscriptionState.Canceled, SubscriptionState.OnHold))
        {
            result = await Settle(() => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription
                        {
                            ProductHandle = target.Handle,
                            ProductPricePointId = target.DefaultProductPricePointId,
                        }
                    }
                }, cancellationToken: Ct), subscriptionId, OnTarget);
        }
        else
        {
            throw new BillingException(409, $"A subscription that is {StateName(sub)} cannot be switched to another plan.");
        }

        if (!OnTarget(result))
            throw new BillingException(502, "The billing provider accepted the switch but the subscription is not on the new plan.");
        return ToDto(result);
    }

    // ------------------------------------------------------------------ 7. usage for a day

    public async Task<DailyUsageResponse> GetUsageAsync(ClaimsPrincipal principal, int subscriptionId, string? date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date query parameter is required, formatted YYYY-MM-DD.");
        await ReadOwnedAsync(principal, subscriptionId);

        var components = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: Ct));

        var truncated = false;
        var result = new List<ComponentUsageDto>();
        foreach (var component in components.Select(c => c.Component)
                     .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = component!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                // since/until are midnight of the date they carry, in the site's calendar; ask for a wider window and
                // keep only the usages whose own local date (the site's offset travels on created_at) is the day asked.
                var batch = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = AsDate(day.AddDays(-1)),
                    UntilDate = AsDate(day.AddDays(2)),
                    Page = page,
                    PerPage = PAGE_SIZE,
                }, cancellationToken: Ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, QuantityOf(u.Quantity), u.Memo, u.CreatedAt));
                }
                if (batch.Count < PAGE_SIZE) break;
            }
            result.Add(new ComponentUsageDto(component.ComponentId, component.ComponentHandle, component.Name, component.UnitName,
                entries.Sum(e => e.Quantity), entries));
        }

        return new DailyUsageResponse(subscriptionId, date!, result, truncated);
    }

    private static DateTimeOffset AsDate(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ 8. new plan

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "A plan name is required.");
        if (request.Price == null || request.Price < 0) throw new BillingException(400, "A monthly price of zero or more is required.");
        var cents = request.Price.Value * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "The price can have at most two decimals.");

        var brand = await ResolveBrandAsync(request.Brand, request.BrandId);
        var name = request.Name.Trim();
        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        var familyId = await EnsureBrandFamilyAsync(brand);

        var claimKey = $"plan:{brand.Id}:{slug}";
        if (!await TryClaimAsync(claimKey, keepWhenDone: true))
            throw new BillingException(409, $"A plan named '{name}' is already being created or exists for brand '{brand.Brand}'.");
        try
        {
            var handle = $"{slug}-b{brand.Id}";
            var created = (await Call(() => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Handle = handle,
                        Description = $"{name} ({brand.Brand})",
                        PriceInCents = (long)cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false,
                    }
                }
            }, cancellationToken: Ct))).Product;
            if (created == null) throw new BillingException(502, "The billing provider did not return the new plan.");
            await CompleteClaimAsync(claimKey, created.Id?.ToString(CultureInfo.InvariantCulture));
            return ToPlanDto(created);
        }
        catch
        {
            await ReleaseClaimAsync(claimKey);
            throw;
        }
    }

    private async Task<CatalogBrand> ResolveBrandAsync(string? brand, int? brandId)
    {
        var brands = await _brands.ListAsync(Ct);
        CatalogBrand? found = null;
        if (brandId != null) found = brands.FirstOrDefault(b => b.Id == brandId);
        else if (!string.IsNullOrWhiteSpace(brand))
        {
            found = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? (int.TryParse(brand, out var id) ? brands.FirstOrDefault(b => b.Id == id) : null);
        }
        else throw new BillingException(400, "A brand is required.");
        return found ?? throw new BillingException(422,
            $"Unknown brand. Plans belong to one of the catalog brands: {string.Join(", ", brands.Select(b => b.Brand))}.");
    }

    /// <summary>One Maxio product family per catalog brand, handle eshop-brand-{id}.</summary>
    private async Task<long> EnsureBrandFamilyAsync(CatalogBrand brand)
    {
        var handle = BRAND_FAMILY_PREFIX + brand.Id;
        async Task<long?> Find()
        {
            var families = await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: Ct));
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
        }

        var existing = await Find();
        if (existing != null) return existing.Value;

        var claimKey = $"family:{brand.Id}";
        if (!await TryClaimAsync(claimKey))
        {
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(500, Ct);
                existing = await Find();
                if (existing != null) return existing.Value;
            }
            throw new BillingException(409, "The brand's plan family is being created; try again.");
        }
        try
        {
            var created = await Call(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } }
            }, cancellationToken: Ct));
            return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing provider did not return the plan family.");
        }
        finally
        {
            await ReleaseClaimAsync(claimKey);
        }
    }

    // ------------------------------------------------------------------ 9. currency price

    public async Task<PlanCurrencyPricesResponse> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3) throw new BillingException(400, "A three-letter currency code is required.");
        if (request.Price == null || request.Price < 0) throw new BillingException(400, "A price of zero or more is required.");

        var product = (await Call(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: Ct))).Product
                      ?? throw new BillingException(404, "Plan not found.");
        if (product.ArchivedAt != null) throw new BillingException(409, "The plan is archived.");
        var pricePointId = product.DefaultProductPricePointId
                           ?? throw new BillingException(409, "The plan has no default price point to price.");

        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: Ct))).Site;
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the shop's own currency; the plan's monthly price already applies in it.");
        if (site?.NonPrimaryCurrencies != null &&
            !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not a currency the shop has enabled.");

        var pricePoint = (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true,
        }, cancellationToken: Ct))).PricePoint ?? throw new BillingException(502, "The billing provider did not return the price point.");

        // every price the plan has (monthly, and trial / initial charge when it defines them) needs a price in the currency
        var wanted = new List<(CurrencyPriceRole Role, decimal? Price)> { (CurrencyPriceRole.Baseline, request.Price) };
        if (pricePoint.TrialPriceInCents is > 0) wanted.Add((CurrencyPriceRole.Trial, request.TrialPrice));
        if (pricePoint.InitialChargeInCents is > 0) wanted.Add((CurrencyPriceRole.Initial, request.InitialPrice));
        foreach (var w in wanted)
        {
            if (w.Price == null) throw new BillingException(422, $"The plan has a {w.Role} price; supply '{(w.Role == CurrencyPriceRole.Trial ? "trialPrice" : "initialPrice")}' too.");
            if (w.Price != decimal.Truncate(w.Price.Value))
                throw new BillingException(422, "Currency prices are whole amounts; fractional prices cannot be set.");
        }

        var claimKey = $"price:{planId}:{currency}";
        if (!await TryClaimAsync(claimKey))
            throw new BillingException(409, $"A {currency} price for this plan is already being set.");
        try
        {
            var existing = pricePoint.CurrencyPrices?.Where(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList()
                           ?? new List<CurrencyPrice>();
            CurrencyPricesResponse response;
            if (existing.Count == 0)
            {
                response = await Call(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = wanted.Select(w => new CreateProductCurrencyPrice
                        { Currency = currency, Price = (int)w.Price!.Value, Role = w.Role }).ToList()
                    }
                }, cancellationToken: Ct));
            }
            else
            {
                var updates = new List<UpdateCurrencyPrice>();
                foreach (var w in wanted)
                {
                    var match = existing.FirstOrDefault(e => e.Role == w.Role);
                    if (match?.Id == null) throw new BillingException(409, "The plan's existing price in this currency is incomplete and cannot be updated.");
                    updates.Add(new UpdateCurrencyPrice { Id = match.Id.Value, Price = (double)w.Price!.Value });
                }
                response = await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = updates }
                }, cancellationToken: Ct));
            }
            return new PlanCurrencyPricesResponse(planId, (response.CurrencyPrices ?? new List<CurrencyPrice>())
                .Select(p => new CurrencyPriceDto(p.Currency, p.Price, p.Role?.ToString())).ToList());
        }
        finally
        {
            await ReleaseClaimAsync(claimKey);
        }
    }

    // ------------------------------------------------------------------ 10. next billing date

    public async Task<NextBillingResponse> SetNextBillingDateAsync(int subscriptionId, string? date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "A date formatted YYYY-MM-DD is required.");

        var sub = await ReadAsync(subscriptionId);
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
            throw new BillingException(409, $"A subscription that is {StateName(sub)} is not billed, so it has no next billing date to set.");

        // the account's calendar: the offset Maxio stamps on this subscription's own timestamps, never UTC or the server's
        var offset = (sub.CreatedAt ?? sub.CurrentPeriodEndsAt ?? throw new BillingException(502, "The billing provider did not say which time zone the account uses.")).Offset;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(422, $"The next billing date must be after today ({today:yyyy-MM-dd}).");

        // noon of that day in the account's zone, so the day is the same whichever way the provider rounds
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        var updated = await Settle(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = subscriptionId,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
        }, cancellationToken: Ct), subscriptionId, s => LocalDate(s.CurrentPeriodEndsAt) == day);

        var billed = updated.CurrentPeriodEndsAt ?? updated.NextAssessmentAt;
        if (LocalDate(billed) != day)
            _logger.LogWarning("Subscription {Id}: asked Maxio to bill on {Day} but it reports {Actual}", subscriptionId, day, billed);
        return new NextBillingResponse(subscriptionId, date!, billed);
    }

    private static DateOnly? LocalDate(DateTimeOffset? t) => t == null ? null : DateOnly.FromDateTime(t.Value.DateTime);

    // ------------------------------------------------------------------ helpers: ownership, state

    private static string RequireUserName(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "Sign in to use subscriptions.");
        return name;
    }

    private async Task<ApiSubscription> ReadOwnedAsync(ClaimsPrincipal principal, int subscriptionId)
    {
        var name = RequireUserName(principal);
        ApiSubscription sub;
        try { sub = await ReadAsync(subscriptionId); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw NotFound(); }
        // someone else's subscription answers exactly like a missing one
        if (sub.Customer?.Reference != CUSTOMER_REFERENCE_PREFIX + name) throw NotFound();
        return sub;
    }

    private static BillingException NotFound() => new(404, "Subscription not found.");

    private async Task<ApiSubscription> ReadAsync(int subscriptionId)
    {
        var response = await Call(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: Ct));
        return response.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    private static bool Is(ApiSubscription s, params SubscriptionState[] states) => s.State != null && states.Any(x => s.State == x);

    private static string StateName(ApiSubscription s) => s.State?.ToString() ?? "in an unknown state";

    /// <summary>
    /// Runs a write on a subscription. When the connection fails after Maxio may have acted, re-reads the
    /// subscription to settle the outcome instead of reporting a failure.
    /// </summary>
    private async Task<ApiSubscription> Settle(Func<Task<SubscriptionResponse>> write, int subscriptionId, Func<ApiSubscription, bool> applied)
    {
        try
        {
            var response = await Call(write);
            return response.Subscription ?? await ReadAsync(subscriptionId);
        }
        catch (BillingException ex) when (ex.StatusCode >= 500 && ex.InnerException is SdkConnectionException or ResponseDeserializationException)
        {
            ApiSubscription? now = null;
            try { now = await ReadAsync(subscriptionId); } catch (BillingException) { /* still unknown */ }
            if (now != null && applied(now)) return now;
            throw;
        }
    }

    // ------------------------------------------------------------------ helpers: claims

    private async Task<bool> TryClaimAsync(string key, bool keepWhenDone = false) // keepWhenDone: caller marks it Done and it stays
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new BillingClaim { Key = key, Status = "InProgress" };
            _db.BillingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(Ct);
                return true;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                // a claim left behind by a crashed request expires
                var stale = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, Ct);
                if (stale != null && stale.Status == "InProgress" && stale.CreatedAt < DateTimeOffset.UtcNow.AddMinutes(-2) && attempt == 0)
                {
                    await ReleaseClaimAsync(key);
                    continue;
                }
                return false;
            }
        }
        return false;
    }

    private async Task CompleteClaimAsync(string key, string? externalId)
    {
        var claim = await _db.BillingClaims.FindAsync(new object[] { key }, CancellationToken.None);
        if (claim == null) return;
        claim.Status = "Done";
        claim.ExternalId = externalId;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseClaimAsync(string key)
    {
        try
        {
            var claim = await _db.BillingClaims.FindAsync(new object[] { key }, CancellationToken.None);
            if (claim == null) return;
            _db.BillingClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release billing claim {Key}", key);
        }
    }

    // ------------------------------------------------------------------ helpers: mapping

    private static PlanDto ToPlanDto(Product p) => new(
        p.Id ?? 0, p.Handle, p.Name, p.Description, (p.PriceInCents ?? 0) / 100m, p.PriceInCents ?? 0, p.Interval,
        p.IntervalUnit?.ToString(), p.ProductFamily?.Name, p.ProductFamily?.Handle);

    private static SubscriptionDto ToDto(ApiSubscription s) => new(
        s.Id ?? 0, s.State?.ToString(), (s.BalanceInCents ?? 0) <= 0, s.BalanceInCents ?? 0, s.Product?.Handle, s.Product?.Name,
        s.Product?.Id, s.PaymentCollectionMethod?.ToString(), s.CurrentPeriodEndsAt, s.CanceledAt, s.CreatedAt);

    private static string Slug(string name)
    {
        var chars = name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        return string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    // ------------------------------------------------------------------ helpers: Maxio error boundary

    /// <summary>The one place SDK failures become <see cref="BillingException"/>s.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (OperationCanceledException) when (_budget.IsCancellationRequested && !_requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider took too long to answer.");
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            var status = (int)ex.StatusCode;
            var detail = Detail(ex);
            _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, ex.Method, ex.RequestUri, detail);
            if (status is 401 or 403) throw new BillingException(502, "The billing provider rejected this application's credentials.", ex);
            if (status == 429) throw new BillingException(503, "The billing provider is busy; try again shortly.", ex);
            if (status == 404) throw new BillingException(404, detail ?? "Not found.", ex);
            if (status is >= 400 and < 500) throw new BillingException(status == 400 ? 422 : status, detail ?? "The billing provider refused the request.", ex);
            throw new BillingException(502, "The billing provider failed to process the request.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "The billing provider could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new BillingException(502, "The billing provider credentials are missing or invalid.", ex);
        }
    }

    private static string? Detail(ApiException ex)
    {
        static string? Join(ErrorListResponse1? e) => e == null ? null : string.Join("; ", e.Errors);
        static string? Map(ErrorArrayMapResponse1? e) => e?.Errors == null ? null : JsonSerializer.Serialize(e.Errors);
        string? raw(RawError r)
        {
            var text = r.ReadAsString();
            return string.IsNullOrWhiteSpace(text) ? null : text.Length > 300 ? text[..300] : text;
        }

        return ex switch
        {
            ApiException<RawError> e => raw(e.Error),
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : null,
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : null,
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b) : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? Map(b) : null,
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? Map(b) : null,
            ApiException<CancelSubscriptionError> e => e.Error.TryGetRawError(out var r) ? raw(r) : "The subscription could not be canceled.",
            _ => null,
        };
    }
}
