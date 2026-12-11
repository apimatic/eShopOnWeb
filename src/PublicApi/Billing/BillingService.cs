using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Every failure the app cannot recover from is a
/// <see cref="BillingException"/> carrying a 4xx/5xx status and a reason.
/// </summary>
public class BillingService
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(5);
    private const int PageSize = 200;
    private const int MaxPages = 20;

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly UserManager<ApplicationUser> _users;
    private readonly CatalogContext _db;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, UserManager<ApplicationUser> users, CatalogContext db,
        IRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _users = users;
        _db = db;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        using var cts = Budget(ct);
        var (products, truncated) = await ListOfferedProductsAsync(cts.Token);
        return new ListPlansResponse(products.Select(ToPlan).ToList(), truncated);
    }

    private static PlanDto ToPlan(Product p) =>
        new(p.Handle ?? string.Empty, p.Name ?? string.Empty, p.Description, p.PriceInCents, p.Interval,
            p.IntervalUnit?.Value, p.ProductFamily?.Name);

    /// <summary>Non-archived products: the plans this application offers.</summary>
    private async Task<(List<Product> Products, bool Truncated)> ListOfferedProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await RunRaw(() => _maxio.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt is null));
            if (batch.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    private async Task<Product> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (products, _) = await ListOfferedProductsAsync(ct);
        var plan = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return plan ?? throw new BillingException(422, $"'{handle}' is not a plan that can be subscribed to.");
    }

    // ----------------------------------------------------------- identity

    private async Task<ApplicationUser> ResolveUserAsync(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user name.");
        var user = await _users.FindByNameAsync(name);
        return user ?? throw new BillingException(401, "The signed-in user no longer exists.");
    }

    private async Task<int> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = user.UserName!;
        var existing = await FindCustomerAsync(reference, ct);
        if (existing is not null) return existing.Value;

        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(422, "The account has no email address, which billing requires.");

        var local = user.Email.Split('@')[0];
        try
        {
            var created = await RunTyped<CustomerResponse, CreateCustomerError>(
                () => _maxio.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "eShopOnWeb customer",
                            Email = user.Email,
                            Reference = reference
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponse1(out var c) ? c.Errors?.ToString() : null);
            return created.Customer.Id ?? throw new BillingException(502, "Maxio created the customer without an id.");
        }
        catch (BillingException ex) when (ex.StatusCode is 422 or 504 or 502)
        {
            // A concurrent create (reference is unique at Maxio) or an unknown outcome: settle by re-reading.
            var settled = await FindCustomerAsync(reference, ct);
            if (settled is not null) return settled.Value;
            throw;
        }
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await RunRaw(() => _maxio.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return found.Customer.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string? userName, SubscribeRequest? request, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        var user = await ResolveUserAsync(userName);
        var plan = await RequireOfferedPlanAsync(request?.PlanHandle, token);
        var customerId = await GetOrCreateCustomerAsync(user, token);

        var held = await RunRaw(() => _maxio.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token));
        if (held.Any(s => string.Equals(s.Subscription.Product?.Handle, plan.Handle, StringComparison.Ordinal)
                          && IsLive(s.Subscription.State)))
            throw new BillingException(409, $"You already have a subscription to plan '{plan.Handle}'.");

        var collection = await GetCollectionMethodAsync(token);
        var claimKey = $"{user.UserName!.ToLowerInvariant()}|{plan.Handle}";
        var reference = Guid.NewGuid().ToString("N");
        await ClaimAsync("subscribe", claimKey, reference,
            "A subscription to this plan is already being created.");
        try
        {
            var created = await RunTyped<SubscriptionResponse, CreateSubscriptionError>(
                () => _maxio.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = collection,
                            Reference = reference
                        }
                    }
                }, cancellationToken: token),
                e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null);
            await ReleaseAsync("subscribe", claimKey);
            _logger.LogInformation("Billing: {User} subscribed to {Plan} (subscription {Id})", user.UserName, plan.Handle, created.Subscription.Id);
            return ToDto(created.Subscription);
        }
        catch (BillingException ex) when (ex.StatusCode is 504 or 502 && ex.InnerException is SdkException)
        {
            // Unknown outcome: the POST may have landed. Settle by reference.
            var found = await TryFindByReferenceAsync(reference, token);
            if (found is not null)
            {
                await ReleaseAsync("subscribe", claimKey);
                return ToDto(found);
            }
            // Unknown: keep the claim so the duplicate stays refused until it expires/settles.
            throw new BillingException(504, "The outcome of the subscription request is unknown; check your subscriptions before retrying.", ex);
        }
        catch (BillingException)
        {
            await ReleaseAsync("subscribe", claimKey);
            throw;
        }
    }

    private async Task<Subscription?> TryFindByReferenceAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private CollectionMethod? _collectionMethod;

    private async Task<CollectionMethod> GetCollectionMethodAsync(CancellationToken ct)
    {
        if (_collectionMethod is not null) return _collectionMethod;
        var site = await RunRaw(() => _maxio.Sites.ReadSite(cancellationToken: ct));
        // No card details are taken: the subscription is billed by invoice / remittance.
        return _collectionMethod = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    private static bool IsLive(SubscriptionState? s) =>
        s is not null && s != SubscriptionState.Canceled && s != SubscriptionState.Expired && s != SubscriptionState.FailedToCreate;

    // ------------------------------------------------------- read / own check

    private async Task<Subscription> LoadOwnedAsync(string? userName, int subscriptionId, CancellationToken ct)
    {
        var user = await ResolveUserAsync(userName);
        var sub = await LoadSubscriptionAsync(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, user.UserName, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> LoadSubscriptionAsync(int subscriptionId, CancellationToken ct)
    {
        var r = await RunRaw(() => _maxio.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));
        return r.Subscription;
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "Maxio did not report the subscription balance, so it cannot be determined whether it is paid.");
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.BalanceInCents,
            s.BalanceInCents <= 0, s.Currency, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string? userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        return ToDto(await LoadOwnedAsync(userName, id, cts.Token));
    }

    // ------------------------------------------------- pause/resume/cancel...

    public async Task<SubscriptionDto> PauseAsync(string? userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var sub = await LoadOwnedAsync(userName, id, cts.Token);
        if (sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.Paused)
            throw new BillingException(409, "The subscription is already paused.");
        if (!IsLive(sub.State))
            throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be paused.");
        return await WriteAsync(id, cts.Token,
            () => _maxio.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: cts.Token),
            ListErr<PauseSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
            s => s.State == SubscriptionState.OnHold);
    }

    public async Task<SubscriptionDto> ResumeAsync(string? userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var sub = await LoadOwnedAsync(userName, id, cts.Token);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, "Only a paused subscription can be resumed.");
        return await WriteAsync(id, cts.Token,
            () => _maxio.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: cts.Token),
            ListErr<ResumeSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
            s => s.State != SubscriptionState.OnHold);
    }

    public async Task<SubscriptionDto> CancelAsync(string? userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var sub = await LoadOwnedAsync(userName, id, cts.Token);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already cancelled.");
        // Retries are off: a resent DELETE would answer "already cancelled" and mask the success.
        return await WriteAsync<CancelSubscriptionError>(id, cts.Token,
            () => _maxio.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id },
                new RequestOptions { MaxRetries = 0 }, cts.Token),
            e => e.TryGetCancelSubscriptionErrorResponse(out var any)
                ? (any.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors)
                    : any.TryGetSingleErrorResponse1(out var one) ? one.Error : null)
                : null,
            s => s.State == SubscriptionState.Canceled);
    }

    public async Task<SubscriptionDto> RestartAsync(string? userName, int id, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var sub = await LoadOwnedAsync(userName, id, cts.Token);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        return await WriteAsync(id, cts.Token,
            () => _maxio.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true }
            }, new RequestOptions { MaxRetries = 0 }, cts.Token),
            ListErr<ReactivateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
            s => s.State != SubscriptionState.Canceled);
    }

    // ----------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(string? userName, int id, SwitchPlanRequest? request, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, token);
        var plan = await RequireOfferedPlanAsync(request?.PlanHandle, token);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");

        var handle = plan.Handle!;
        Func<Subscription, bool> achieved = s => string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal);
        SubscriptionDto dto;
        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
        {
            dto = await WriteAsync(id, token,
                () => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = handle }
                    }
                }, cancellationToken: token),
                ListErr<MigrateSubscriptionProductError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
                achieved);
        }
        else
        {
            // Migration only accepts active/trialing subscriptions; any other state changes product in place.
            dto = await WriteAsync(id, token,
                () => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                }, cancellationToken: token),
                ListErr<UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
                achieved);
        }

        // Verify the subscription really is on the new plan now.
        var after = await LoadSubscriptionAsync(id, token);
        if (!achieved(after))
            throw new BillingException(502, "Maxio accepted the plan switch but the subscription is not on the new plan.");
        return ToDto(after);
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageResponseDto> GetUsageAsync(string? userName, int id, string? dateText, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "date is required, formatted yyyy-MM-dd.");

        using var cts = Budget(ct);
        var token = cts.Token;
        await LoadOwnedAsync(userName, id, token);

        var components = await RunRaw(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));

        // Maxio reads the bounds as midnight in the site's time zone (inclusive upper bound): ask for a wider
        // window, then keep only the records whose own (site-local) calendar date is the requested day.
        var since = new DateTimeOffset(date.AddDays(-1), TimeSpan.Zero);
        var until = new DateTimeOffset(date.AddDays(2), TimeSpan.Zero);

        var result = new List<UsageComponentDto>();
        var anyTruncated = false;
        foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = c!.ComponentId!.Value;
            decimal total = 0;
            var records = 0;
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await RunRaw(() => _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: token));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is null || u.CreatedAt.Value.Date != date.Date) continue;
                    records++;
                    total += ParseQuantity(u.Quantity);
                }
                if (batch.Count < PageSize) { truncated = false; break; }
            }
            anyTruncated |= truncated;
            result.Add(new UsageComponentDto(componentId, c.ComponentHandle, c.Name, c.UnitName, total, records, truncated));
        }
        return new UsageResponseDto(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    private static decimal ParseQuantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "Maxio returned a usage quantity that could not be read.");
    }

    // ------------------------------------------------------------ admin: plans

    public async Task<CreatePlanResponse> CreatePlanAsync(CreatePlanRequest? request, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        if (request is null || string.IsNullOrWhiteSpace(request.Name))
            throw new BillingException(400, "name is required.");
        if (request.Price is null || request.Price < 0)
            throw new BillingException(400, "price is required and must not be negative.");
        if (decimal.Round(request.Price.Value, 2) != request.Price.Value)
            throw new BillingException(400, "price must have at most two decimals.");
        if (request.BrandId is null && string.IsNullOrWhiteSpace(request.Brand))
            throw new BillingException(400, "brandId or brand is required.");

        var brands = await _brands.ListAsync(token);
        var brand = request.BrandId is not null
            ? brands.FirstOrDefault(b => b.Id == request.BrandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null)
            throw new BillingException(422, "The brand is not one of the brands in the catalog.");

        var handle = Slug(request.Name);
        if (handle.Length == 0)
            throw new BillingException(400, "name must contain letters or digits.");
        var cents = (long)decimal.Round(request.Price.Value * 100m);

        var familyId = await GetOrCreateFamilyAsync(brand, token);

        await ClaimAsync("plan", handle, handle, "A plan with this name already exists or is being created.");
        try
        {
            var created = await RunTyped<ProductResponse, CreateProductError>(
                () => _maxio.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = request.Name.Trim(),
                            Handle = handle,
                            Description = request.Name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, cancellationToken: token),
                e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null);
            await ReleaseAsync("plan", handle);
            var p = created.Product;
            return new CreatePlanResponse(p.Id ?? 0, p.Handle, p.Name, cents, brand.Brand);
        }
        catch (BillingException ex) when (ex.StatusCode is 504 or 502 && ex.InnerException is SdkException)
        {
            try
            {
                var found = await _maxio.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token);
                await ReleaseAsync("plan", handle);
                return new CreatePlanResponse(found.Product.Id ?? 0, found.Product.Handle, found.Product.Name, cents, brand.Brand);
            }
            catch (Exception)
            {
                throw new BillingException(504, "The outcome of the plan creation is unknown; list plans before retrying.", ex);
            }
        }
        catch (BillingException)
        {
            await ReleaseAsync("plan", handle);
            throw;
        }
    }

    private static string Slug(string name) =>
        Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private async Task<int> GetOrCreateFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = $"eshop-brand-{brand.Id}";
        async Task<int?> Find()
        {
            var families = await RunRaw(() => _maxio.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f.ArchivedAt is null && string.Equals(f.Handle, handle, StringComparison.Ordinal))?.Id;
        }

        var existing = await Find();
        if (existing is not null) return existing.Value;
        try
        {
            var created = await RunTyped<ProductFamilyResponse, CreateProductFamilyError>(
                () => _maxio.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? string.Join("; ", l.Errors) : null);
            return created.ProductFamily.Id ?? throw new BillingException(502, "Maxio created the product family without an id.");
        }
        catch (BillingException ex) when (ex.StatusCode is 422 or 504 or 502)
        {
            // A concurrent create (handle taken) or an unknown outcome: settle by re-listing.
            var settled = await Find();
            if (settled is not null) return settled.Value;
            throw;
        }
    }

    // ---------------------------------------------------- admin: currency price

    public async Task<CurrencyPriceResponse> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest? request, CancellationToken ct)
    {
        using var cts = Budget(ct);
        var token = cts.Token;
        if (request is null || string.IsNullOrWhiteSpace(request.Currency))
            throw new BillingException(400, "currency is required.");
        if (request.Price is null || request.Price < 0)
            throw new BillingException(400, "price is required and must not be negative.");
        var currency = request.Currency.Trim().ToUpperInvariant();

        var product = (await RunRaw(() => _maxio.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: token))).Product;
        if (product.ArchivedAt is not null)
            throw new BillingException(409, "The plan is archived.");
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(502, "Maxio reported no default price point for the plan.");

        var site = (await RunRaw(() => _maxio.Sites.ReadSite(cancellationToken: token))).Site;
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the plan's primary currency; give a price in another currency.");
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not a currency defined on the billing site. Defined: {string.Join(", ", allowed)}.");

        var point = (await RunRaw(() => _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId),
            PricePointId = PricePointIdModel.Int(pricePointId),
            CurrencyPrices = true
        }, cancellationToken: token))).PricePoint;
        if (point.Type == PricePointType.Custom)
            throw new BillingException(422, "Currency prices cannot be set on a custom price point.");
        if (point.TrialPriceInCents is not null || point.InitialChargeInCents is not null)
            throw new BillingException(422, "The plan's price point has a trial or setup fee, which is not supported here.");

        var existing = point.CurrencyPrices?.FirstOrDefault(c =>
            string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);

        var claimKey = $"{planId}|{currency}";
        await ClaimAsync("currency-price", claimKey, null, "A price in this currency is already being set.");
        try
        {
            CurrencyPricesResponse response;
            if (existing?.Id is not null)
            {
                var priceId = existing.Id.Value;
                response = await RunTyped<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    () => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = priceId, Price = (double)request.Price.Value }]
                        }
                    }, cancellationToken: token),
                    ErrMap<UpdateProductCurrencyPricesError>);
            }
            else
            {
                if (decimal.Round(request.Price.Value) != request.Price.Value)
                    throw new BillingException(422, "A new currency price must be a whole number of currency units.");
                var whole = (int)request.Price.Value;
                response = await RunTyped<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _maxio.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = whole, Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: token),
                    ErrMap<CreateProductCurrencyPricesError>);
            }
            await ReleaseAsync("currency-price", claimKey);
            var stored = response.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (stored?.Price is null)
                throw new BillingException(502, "Maxio did not echo the stored currency price.");
            return new CurrencyPriceResponse(planId, currency, (decimal)stored.Price.Value, stored.FormattedPrice);
        }
        catch (BillingException ex) when (ex.StatusCode is 504 or 502 && ex.InnerException is SdkException)
        {
            var reread = (await _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: token)).PricePoint;
            var hit = reread.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Price is not null);
            if (hit is not null)
            {
                await ReleaseAsync("currency-price", claimKey);
                return new CurrencyPriceResponse(planId, currency, (decimal)hit.Price!.Value, hit.FormattedPrice);
            }
            throw new BillingException(504, "The outcome of the currency price request is unknown; read the plan before retrying.", ex);
        }
        catch (BillingException)
        {
            await ReleaseAsync("currency-price", claimKey);
            throw;
        }

        static string? ErrMap<TE>(TE e) where TE : ApiError => null;
    }

    // ------------------------------------------------- admin: next billing date

    public async Task<NextBillingDateResponse> SetNextBillingDateAsync(int id, NextBillingDateRequest? request, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(request?.NextBillingDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "nextBillingDate is required, formatted yyyy-MM-dd.");
        if (date.Date <= DateTime.UtcNow.Date)
            throw new BillingException(422, "nextBillingDate must be after today.");

        using var cts = Budget(ct);
        var token = cts.Token;
        var sub = await LoadSubscriptionAsync(id, token);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw new BillingException(409, $"A subscription in state '{sub.State}' has no scheduled billing date to change.");

        // Noon UTC: a date-only value means noon in the site's zone, and midnight UTC could fall on the previous local day.
        var at = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, TimeSpan.Zero);
        var dto = await WriteAsync(id, token,
            () => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: token),
            ListErr<UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var l) ? l : null),
            s => s.CurrentPeriodEndsAt?.Date == date.Date);

        var after = await LoadSubscriptionAsync(id, token);
        if (after.CurrentPeriodEndsAt?.Date != date.Date)
            throw new BillingException(502, "Maxio accepted the request but the next billing date was not changed to the requested date.");
        return new NextBillingDateResponse(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ToDto(after));
    }

    // ------------------------------------------------------------- plumbing

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private static Func<TError, string?> ListErr<TError>(Func<TError, ErrorListResponse1?> read) where TError : ApiError =>
        e => read(e) is { } l ? string.Join("; ", l.Errors) : null;

    /// <summary>A write on a subscription. On an unknown outcome the subscription is re-read to settle it.</summary>
    private async Task<SubscriptionDto> WriteAsync<TError>(int id, CancellationToken ct, Func<Task<SubscriptionResponse>> call,
        Func<TError, string?> detail, Func<Subscription, bool> achieved) where TError : ApiError
    {
        try
        {
            var r = await RunTyped(call, detail);
            return ToDto(r.Subscription);
        }
        catch (BillingException ex) when (ex.StatusCode is 504 or 502 && ex.InnerException is SdkException)
        {
            Subscription? after = null;
            try { after = await LoadSubscriptionAsync(id, ct); } catch (Exception) { /* still unknown */ }
            if (after is not null && achieved(after)) return ToDto(after);
            throw new BillingException(504, "The outcome of the change is unknown; read the subscription before retrying.", ex);
        }
    }

    private async Task ClaimAsync(string kind, string key, string? reference, string conflictMessage)
    {
        var claim = new BillingClaim { Kind = kind, Key = key, ClaimedAt = DateTimeOffset.UtcNow, Reference = reference };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _db.ChangeTracker.Clear();
            _db.BillingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync();
                return;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.ChangeTracker.Clear();
                if (attempt == 0 && await DropStaleClaimAsync(kind, key)) continue;
                throw new BillingException(409, conflictMessage);
            }
        }
    }

    private async Task<bool> DropStaleClaimAsync(string kind, string key)
    {
        var existing = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Kind == kind && c.Key == key);
        if (existing is null || DateTimeOffset.UtcNow - existing.ClaimedAt < StaleClaimAge) return false;
        await ReleaseAsync(kind, key);
        return true;
    }

    private async Task ReleaseAsync(string kind, string key)
    {
        _db.ChangeTracker.Clear();
        _db.BillingClaims.Remove(new BillingClaim { Kind = kind, Key = key });
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { /* already gone */ }
        finally { _db.ChangeTracker.Clear(); }
    }

    private Task<T> RunRaw<T>(Func<Task<T>> call) =>
        Execute(call, ex => ex is ApiException<RawError> r ? Trim(r.Error.ReadAsString()) : null);

    private Task<T> RunTyped<T, TError>(Func<Task<T>> call, Func<TError, string?>? detail) where TError : ApiError =>
        Execute(call, ex =>
        {
            if (ex is not ApiException<TError> t) return null;
            string? text = null;
            try { text = detail?.Invoke(t.Error); } catch (Exception) { /* fall back to the raw body */ }
            if (text is null && t.Error.TryGetRawError(out var raw)) text = Trim(raw.ReadAsString());
            return text;
        });

    /// <summary>The one catch ladder every Maxio call goes through.</summary>
    private async Task<T> Execute<T>(Func<Task<T>> call, Func<ApiException, string?> detail)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: outcome unknown (the call may have succeeded); otherwise the provider rejected it.
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new BillingException(502, "Billing returned a response that could not be processed.", ex);
            throw Translate((int)ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw Translate((int)ex.StatusCode, detail(ex), ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio call failed to connect");
            throw new BillingException(504, "The billing system could not be reached; the outcome is unknown.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing is temporarily unavailable.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new BillingException(504, "The billing request took too long.", ex);
        }
    }

    private static string? Trim(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private BillingException Translate(int status, string? detail, Exception inner)
    {
        _logger.LogWarning("Maxio refused a call with {Status}: {Detail}", status, detail);
        var reason = string.IsNullOrWhiteSpace(detail) ? "Maxio refused the request." : detail;
        return status switch
        {
            404 => new BillingException(404, "Not found in the billing system.", inner),
            401 or 403 => new BillingException(502, "Billing is temporarily unavailable.", inner),
            429 => new BillingException(503, "Billing is busy; try again shortly.", inner),
            409 => new BillingException(409, reason, inner),
            >= 400 and < 500 => new BillingException(422, reason, inner),
            _ => new BillingException(502, "The billing system failed to process the request.", inner)
        };
    }
}
