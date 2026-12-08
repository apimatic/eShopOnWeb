using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int BrandId, string Brand);

public record PlansResponse(IReadOnlyList<PlanDto> Plans);

public record SubscriptionDto(
    int Id, string State, string PlanHandle, string PlanName, bool Paid, long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Entries);

public record UsageDayDto(int SubscriptionId, string Date, string DayDefinition, IReadOnlyList<ComponentUsageDto> Components);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record Outcome<T>(int Status, T Body);

/// <summary>
/// All Maxio calls for the shop. Maxio is the system of record; nothing about subscriptions is stored locally.
/// </summary>
public class BillingService
{
    public const string FamilyHandlePrefix = "eshop-brand-";
    private static readonly Regex FamilyHandle = new("^" + FamilyHandlePrefix + "(\\d+)$", RegexOptions.Compiled);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private const int PerPage = 200;
    private const int MaxPages = 50;

    // Identical concurrent requests are one intent: they share the first request's result.
    private static readonly ConcurrentDictionary<string, Lazy<Task<object>>> InFlight = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _log = log;
    }

    // ---------------------------------------------------------------- plumbing

    private static CancellationTokenSource Link(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static BillingException Fail(int maxioStatus, string? detail)
    {
        var d = string.IsNullOrWhiteSpace(detail) ? "Maxio refused the request." : detail!;
        if (d.Length > 400) d = d[..400];
        return maxioStatus switch
        {
            404 => new BillingException(404, "Not found in the billing system."),
            401 or 403 => new BillingException(502, "The billing system is not available."),
            429 => new BillingException(503, "The billing system is busy, try again shortly."),
            >= 400 and < 500 => new BillingException(422, d),
            _ => new BillingException(502, "The billing system failed to process the request.")
        };
    }

    private static string RawText(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return "Maxio refused the request."; }
    }

    /// <summary>Runs a Case-B (RawError) operation, translating every SDK failure.</summary>
    private async Task<T> Run<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw Fail((int)ex.StatusCode, RawText(ex.Error)); }
        catch (ApiException ex) { throw Fail((int)ex.StatusCode, null); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing system did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "The billing system is unreachable.", ex); }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or rejected");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
    }

    /// <summary>Runs a Case-A operation whose 422 body is an error list.</summary>
    private async Task<T> Run<T, TError>(Func<Task<T>> call, Func<TError, string?> describe) where TError : ApiError
    {
        try { return await call(); }
        catch (ApiException<TError> ex)
        {
            string? text = null;
            try { text = describe(ex.Error); } catch { /* keep generic reason */ }
            throw Fail((int)ex.StatusCode, text);
        }
        catch (ApiException ex) { throw Fail((int)ex.StatusCode, null); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing system did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "The billing system is unreachable.", ex); }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or rejected");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
    }

    private static string? Raw(ApiError e) => e.TryGetRawError(out var r) ? RawText(r) : null;

    private static string? MapErr(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? errors) =>
        errors is { Count: > 0 }
            ? string.Join("; ", errors.Select(kv => kv.Key + ": " + kv.Value.ToString().Trim('[', ']').Replace("\"", "")))
            : null;

    private static string? ErrList(IReadOnlyList<string>? errors) =>
        errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    private static bool Is(SubscriptionState? s, SubscriptionState target) => s != null && s == target;

    // ---------------------------------------------------------------- plans

    private async Task<Dictionary<int, string>> BrandMap(CancellationToken ct) =>
        (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);

    /// <summary>The offered set: the only source of plan handles for subscribe / switch / currency pricing.</summary>
    private async Task<List<(Product Product, int BrandId, string Brand)>> OfferedAsync(CancellationToken ct)
    {
        var brands = await BrandMap(ct);
        var result = new List<(Product, int, string)>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPages)
                throw new BillingException(502, "The plan list is too large to read completely.");
            var batch = await Run(() => _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PerPage },
                cancellationToken: ct));
            foreach (var item in batch)
            {
                var p = item.Product;
                if (p?.Handle == null || p.ArchivedAt != null) continue;
                var fh = p.ProductFamily?.Handle;
                if (fh == null) continue;
                var m = FamilyHandle.Match(fh);
                if (!m.Success) continue;
                var brandId = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                if (!brands.TryGetValue(brandId, out var brand)) continue;
                result.Add((p, brandId, brand));
            }
            if (batch.Count < PerPage) break;
        }
        return result;
    }

    private static PlanDto ToPlan((Product Product, int BrandId, string Brand) o) =>
        new(o.Product.Id ?? 0, o.Product.Handle!, o.Product.Name ?? o.Product.Handle!,
            (o.Product.PriceInCents ?? 0) / 100m, o.BrandId, o.Brand);

    public async Task<PlansResponse> ListPlansAsync(CancellationToken requestCt)
    {
        using var cts = Link(requestCt);
        var offered = await OfferedAsync(cts.Token);
        return new PlansResponse(offered.Select(ToPlan).OrderBy(p => p.Brand).ThenBy(p => p.Name).ToList());
    }

    // ---------------------------------------------------------------- admin: plans

    public record CreatePlanInput(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);

    private static string Slug(string s)
    {
        var slug = Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug;
    }

    public Task<Outcome<PlanDto>> CreatePlanAsync(CreatePlanInput input, CancellationToken requestCt)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
            throw new BillingException(400, "A plan name is required.");
        if (input.MonthlyPrice is null || input.MonthlyPrice < 0 || decimal.Round(input.MonthlyPrice.Value, 2) != input.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a non-negative amount with at most two decimals.");
        if (input.BrandId is null && string.IsNullOrWhiteSpace(input.Brand))
            throw new BillingException(400, "A brand (brandId or brand name) is required.");
        var handle = Slug(input.Name!);
        if (handle.Length == 0)
            throw new BillingException(400, "The plan name must contain letters or digits.");

        return SingleFlight($"plan|{input.BrandId}|{input.Brand?.ToLowerInvariant()}|{handle}",
            () => CreatePlanCoreAsync(input, handle, requestCt));
    }

    private async Task<Outcome<PlanDto>> CreatePlanCoreAsync(CreatePlanInput input, string handle, CancellationToken requestCt)
    {
        using var cts = Link(requestCt);
        var ct = cts.Token;
        var brands = await BrandMap(ct);
        int brandId;
        if (input.BrandId is int id)
        {
            if (!brands.ContainsKey(id))
                throw new BillingException(422, $"Brand {id} is not in the shop's catalog.");
            brandId = id;
        }
        else
        {
            var match = brands.Where(b => string.Equals(b.Value, input.Brand!.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (match.Count != 1)
                throw new BillingException(422, $"Brand '{input.Brand}' is not in the shop's catalog.");
            brandId = match[0].Key;
        }

        var familyHandle = FamilyHandlePrefix + brandId.ToString(CultureInfo.InvariantCulture);
        var family = await EnsureFamilyAsync(familyHandle, brands[brandId], ct);

        var existing = (await OfferedAsync(ct)).FirstOrDefault(o => o.Product.Handle == handle);
        if (existing.Product != null)
            throw new BillingException(409, $"A plan '{handle}' already exists.");

        var cents = (long)decimal.Round(input.MonthlyPrice!.Value * 100m, 0, MidpointRounding.AwayFromZero);
        var created = await Run<ProductResponse, CreateProductError>(
            () => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = family.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = input.Name!.Trim(),
                        Handle = handle,
                        Description = input.Name!.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false
                    }
                }
            }, cancellationToken: ct),
            e => e.Match(l => ErrList(l.Errors), r => RawText(r)));
        var p = created.Product ?? throw new BillingException(502, "The billing system returned no plan.");
        _log.LogInformation("Maxio: created plan {Handle} ({Id}) in brand {Brand}", p.Handle, p.Id, brandId);
        return new Outcome<PlanDto>(201, ToPlan((p, brandId, brands[brandId])));
    }

    private async Task<int> EnsureFamilyAsync(string handle, string name, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await Run(() => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt == null)?.Id;
        }

        var found = await Find();
        if (found != null) return found.Value;
        try
        {
            var created = await Run<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = name, Handle = handle }
                        }
                    }, cancellationToken: ct),
                e => e.Match(l => ErrList(l.Errors), r => RawText(r)));
            if (created.ProductFamily?.Id is int cid) return cid;
        }
        catch (BillingException)
        {
            // Another request may have created it between our lookup and create: re-read.
            var again = await Find();
            if (again != null) return again.Value;
            throw;
        }
        return await Find() ?? throw new BillingException(502, "The product family could not be created.");
    }

    // ---------------------------------------------------------------- admin: currency prices

    public Task<Outcome<CurrencyPriceDto>> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken requestCt)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (price is null || price <= 0)
            throw new BillingException(400, "price must be greater than zero.");
        var cur = currency.Trim().ToUpperInvariant();
        return SingleFlight($"currency|{planId}|{cur}", () => SetCurrencyPriceCoreAsync(planId, cur, price.Value, requestCt));
    }

    private async Task<Outcome<CurrencyPriceDto>> SetCurrencyPriceCoreAsync(int planId, string cur, decimal price, CancellationToken requestCt)
    {
        using var cts = Link(requestCt);
        var ct = cts.Token;

        var offered = (await OfferedAsync(ct)).FirstOrDefault(o => o.Product.Id == planId);
        if (offered.Product == null)
            throw new BillingException(404, $"Plan {planId} is not an offered plan.");
        var pricePointId = offered.Product.DefaultProductPricePointId
            ?? throw new BillingException(422, "The plan has no default price point.");

        var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site?.Currency, cur, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{cur} is the plan's primary currency; set the plan's price instead.");

        async Task<CurrencyPrice?> ReadExisting()
        {
            var pp = await Run(() => _client.ProductPricePoints.ReadProductPricePoint(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true
                }, cancellationToken: ct));
            return pp.PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));
        }

        var current = await ReadExisting();
        if (current?.Id == null)
        {
            try
            {
                var whole = (int)decimal.Round(price, 0, MidpointRounding.AwayFromZero);
                var created = await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice { Currency = cur, Price = whole, Role = CurrencyPriceRole.Baseline }
                                }
                            }
                        }, cancellationToken: ct),
                    e => e.Match(m => MapErr(m.Errors), r => RawText(r)));
                current = created.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));
            }
            catch (BillingException)
            {
                current = await ReadExisting(); // the price may already exist (earlier attempt / other instance)
                if (current?.Id == null) throw;
            }
            current ??= await ReadExisting();
        }

        var id = current?.Id ?? throw new BillingException(502, "The currency price could not be confirmed.");
        if (current.Price is not double cp || Math.Abs((decimal)cp - price) > 0.0001m)
        {
            await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = id, Price = (double)price } }
                        }
                    }, cancellationToken: ct),
                e => e.Match(m => MapErr(m.Errors), r => RawText(r)));
        }
        _log.LogInformation("Maxio: plan {PlanId} priced in {Currency}", planId, cur);
        return new Outcome<CurrencyPriceDto>(200, new CurrencyPriceDto(planId, cur, price));
    }

    // ---------------------------------------------------------------- customers

    private async Task<int> EnsureCustomerAsync(string userName, CancellationToken ct)
    {
        async Task<int?> Read()
        {
            try
            {
                var r = await _client.Customers.ReadCustomerByReference(
                    new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = userName },
                    cancellationToken: ct);
                return r.Customer?.Id;
            }
            catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
            catch (ApiException ex) { throw Fail((int)ex.StatusCode, null); }
            catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing system did not answer in time.", ex); }
            catch (SdkConnectionException ex) { throw new BillingException(502, "The billing system is unreachable.", ex); }
            catch (AuthSchemeException ex) { throw new BillingException(502, "The billing system is not available.", ex); }
        }

        var existing = await Read();
        if (existing != null) return existing.Value;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            email = userName.Contains('@') ? userName : userName + "@example.com";
        var first = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
        try
        {
            var created = await Run<CustomerResponse, CreateCustomerError>(
                () => _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = first,
                                LastName = "Shopper",
                                Email = email!,
                                Reference = userName
                            }
                        }
                    }, cancellationToken: ct),
                e => Raw(e));
            if (created.Customer?.Id is int cid) return cid;
        }
        catch (BillingException)
        {
            var again = await Read(); // unknown outcome / race: settle by re-reading by reference
            if (again != null) return again.Value;
            throw;
        }
        return await Read() ?? throw new BillingException(502, "The customer could not be created.");
    }

    // ---------------------------------------------------------------- subscriptions

    private static readonly HashSet<string> DeadStates = new() { "canceled", "expired" };

    private static bool IsLive(Subscription s) => s.State != null && !DeadStates.Contains(s.State.Value);

    public Task<Outcome<SubscriptionDto>> SubscribeAsync(string userName, string? planHandle, CancellationToken requestCt)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var handle = planHandle.Trim();
        return SingleFlight($"subscribe|{userName}|{handle}", () => SubscribeCoreAsync(userName, handle, requestCt));
    }

    private async Task<Outcome<SubscriptionDto>> SubscribeCoreAsync(string userName, string handle, CancellationToken requestCt)
    {
        using var cts = Link(requestCt);
        var ct = cts.Token;

        var plan = (await OfferedAsync(ct)).FirstOrDefault(o => o.Product.Handle == handle);
        if (plan.Product == null)
            throw new BillingException(404, $"Plan '{handle}' is not one of the plans on offer.");

        var customerId = await EnsureCustomerAsync(userName, ct);

        // The provider may already hold this subscription (earlier attempt, another instance): same success.
        var current = await Run(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct));
        var already = current.Select(c => c.Subscription).FirstOrDefault(s => s != null && s.Product?.Handle == handle && IsLive(s));
        if (already?.Id != null)
            return new Outcome<SubscriptionDto>(200, await ToDto(already, ct));

        var site = (await Run(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var collection = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var components = new List<CreateSubscriptionComponent>();
        var familyId = plan.Product.ProductFamily?.Id;
        if (familyId != null)
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages)
                    throw new BillingException(502, "The component list is too large to read completely.");
                var batch = await Run(() => _client.Components.ListComponentsForProductFamily(
                    new MaxioAdvancedBilling.Requests.Components.ListComponentsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId.Value, Page = page, PerPage = PerPage
                    }, cancellationToken: ct));
                foreach (var c in batch)
                {
                    var comp = c.Component;
                    if (comp?.Id != null && comp.Archived != true && comp.Kind == ComponentKind.MeteredComponent)
                        components.Add(new CreateSubscriptionComponent { ComponentId = comp.Id.Value });
                }
                if (batch.Count < PerPage) break;
            }
        }

        try
        {
            var created = await Run<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = collection,
                                Components = components.Count > 0 ? components : null
                            }
                        }
                    }, cancellationToken: ct),
                e => e.Match(l => ErrList(l.Errors), r => RawText(r)));
            var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            _log.LogInformation("Maxio: created subscription {Id} for plan {Handle}", sub.Id, handle);
            return new Outcome<SubscriptionDto>(201, await ToDto(sub, ct));
        }
        catch (BillingException ex) when (ex.StatusCode >= 500)
        {
            // Outcome unknown: re-read the customer's subscriptions before reporting anything.
            var after = await Run(() => _client.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
                cancellationToken: ct));
            var landed = after.Select(c => c.Subscription).FirstOrDefault(s => s != null && s.Product?.Handle == handle && IsLive(s));
            if (landed?.Id != null) return new Outcome<SubscriptionDto>(200, await ToDto(landed, ct));
            throw;
        }
    }

    private bool Owned(Subscription s, string userName)
    {
        var family = s.Product?.ProductFamily?.Handle;
        return string.Equals(s.Customer?.Reference, userName, StringComparison.Ordinal)
               && family != null && FamilyHandle.IsMatch(family);
    }

    /// <summary>Ownership loader. Unknown and foreign subscriptions are both 404.</summary>
    private async Task<Subscription> LoadOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        Subscription? sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId },
                cancellationToken: ct)).Subscription;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        catch (ApiException ex) { throw Fail((int)ex.StatusCode, null); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing system did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "The billing system is unreachable.", ex); }
        catch (AuthSchemeException ex) { throw new BillingException(502, "The billing system is not available.", ex); }
        if (sub == null || !Owned(sub, userName))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReloadAsync(int id, CancellationToken ct) =>
        (await Run(() => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
            cancellationToken: ct))).Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");

    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        // paid == the shopper owes nothing: no outstanding balance and no open invoice with an amount due.
        if (sub.BalanceInCents is null or > 0) return false;
        try
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) throw new BillingException(502, "Too many invoices to determine the payment status.");
                var r = await _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage
                }, cancellationToken: ct);
                var invoices = r.Invoices ?? new List<Invoice>();
                foreach (var inv in invoices)
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                        return false;
                if (invoices.Count < PerPage) break;
            }
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500)
        {
            // Invoices are not available for this site: the subscription balance is authoritative.
        }
        catch (ApiException ex) { throw Fail((int)ex.StatusCode, null); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing system did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "The billing system is unreachable.", ex); }
        return true;
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct) =>
        new(s.Id ?? 0, s.State?.Value ?? "unknown", s.Product?.Handle ?? "", s.Product?.Name ?? "",
            await IsPaidAsync(s, ct), s.BalanceInCents ?? 0, s.CurrentPeriodEndsAt, s.NextAssessmentAt);

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int subscriptionId, CancellationToken requestCt)
    {
        using var cts = Link(requestCt);
        var sub = await LoadOwnedAsync(userName, subscriptionId, cts.Token);
        return await ToDto(sub, cts.Token);
    }

    // ---- pause / resume / cancel / restart

    public async Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken requestCt)
    {
        using var cts = Link(requestCt);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, ct);
        if (Is(sub.State, SubscriptionState.OnHold)) return await ToDto(sub, ct);
        if (!Is(sub.State, SubscriptionState.Active) && !Is(sub.State, SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription that is '{sub.State?.Value}' cannot be paused.");
        var r = await Run<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.Match(l => ErrList(l.Errors), raw => RawText(raw)));
        return await ToDto(r.Subscription ?? await ReloadAsync(id, ct), ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken requestCt)
    {
        using var cts = Link(requestCt);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, ct);
        if (!Is(sub.State, SubscriptionState.OnHold))
            throw new BillingException(409, $"Only a paused subscription can be resumed; this one is '{sub.State?.Value}'.");
        var r = await Run<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.Match(l => ErrList(l.Errors), raw => RawText(raw)));
        return await ToDto(r.Subscription ?? await ReloadAsync(id, ct), ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken requestCt)
    {
        using var cts = Link(requestCt);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, ct);
        if (Is(sub.State, SubscriptionState.Canceled)) return await ToDto(sub, ct);
        try
        {
            var r = await _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() }
                }, cancellationToken: ct);
            return await ToDto(r.Subscription ?? await ReloadAsync(id, ct), ct);
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            // A repeated cancel (e.g. a resent DELETE) is refused by Maxio: settle by re-reading state.
            var now = await ReloadAsync(id, ct);
            if (Is(now.State, SubscriptionState.Canceled)) return await ToDto(now, ct);
            throw Fail((int)ex.StatusCode, Raw(ex.Error));
        }
        catch (ApiException ex) { throw Fail((int)ex.StatusCode, null); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing system did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "The billing system is unreachable.", ex); }
        catch (AuthSchemeException ex) { throw new BillingException(502, "The billing system is not available.", ex); }
    }

    private static bool Reactivatable(Subscription s) =>
        Is(s.State, SubscriptionState.Canceled) || Is(s.State, SubscriptionState.Unpaid) || Is(s.State, SubscriptionState.TrialEnded);

    private async Task<Subscription> ReactivateAsync(int id, CancellationToken ct)
    {
        var r = await Run<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    // never silently forgive money the shopper owes
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                }, cancellationToken: ct),
            e => e.Match(l => ErrList(l.Errors), raw => RawText(raw)));
        return r.Subscription ?? await ReloadAsync(id, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken requestCt)
    {
        using var cts = Link(requestCt);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, ct);
        if (!Reactivatable(sub))
            throw new BillingException(409, $"Only a cancelled subscription can be restarted; this one is '{sub.State?.Value}'.");
        return await ToDto(await ReactivateAsync(id, ct), ct);
    }

    // ---- switch

    public Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle, CancellationToken requestCt)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        var handle = planHandle.Trim();
        return SingleFlight($"switch|{userName}|{id}|{handle}", () => SwitchCoreAsync(userName, id, handle, requestCt));
    }

    private async Task<SubscriptionDto> SwitchCoreAsync(string userName, int id, string handle, CancellationToken requestCt)
    {
        using var cts = Link(requestCt);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, ct);

        var plan = (await OfferedAsync(ct)).FirstOrDefault(o => o.Product.Handle == handle);
        if (plan.Product == null)
            throw new BillingException(404, $"Plan '{handle}' is not one of the plans on offer.");

        var onTarget = sub.Product?.Handle == handle;
        if (onTarget && (Is(sub.State, SubscriptionState.Active) || Is(sub.State, SubscriptionState.Trialing)))
            return await ToDto(sub, ct);

        if (Is(sub.State, SubscriptionState.OnHold))
        {
            // Paused: the plan changes now and the subscription stays paused.
            var up = await Run<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                    }, cancellationToken: ct),
                e => e.Match(l => ErrList(l.Errors), raw => RawText(raw)));
            return await ToDto(up.Subscription ?? await ReloadAsync(id, ct), ct);
        }

        if (Reactivatable(sub))
        {
            sub = await ReactivateAsync(id, ct);
            if (sub.Product?.Handle == handle) return await ToDto(sub, ct);
        }
        else if (!Is(sub.State, SubscriptionState.Active) && !Is(sub.State, SubscriptionState.Trialing))
        {
            throw new BillingException(409, $"A subscription that is '{sub.State?.Value}' cannot be switched.");
        }

        try
        {
            var r = await Run<SubscriptionResponse, MigrateSubscriptionProductError>(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = false }
                        }
                    }, cancellationToken: ct),
                e => e.Match(l => ErrList(l.Errors), raw => RawText(raw)));
            return await ToDto(r.Subscription ?? await ReloadAsync(id, ct), ct);
        }
        catch (BillingException ex) when (ex.StatusCode >= 500)
        {
            var now = await ReloadAsync(id, ct); // outcome unknown: re-read
            if (now.Product?.Handle == handle) return await ToDto(now, ct);
            throw;
        }
    }

    // ---- usage

    public async Task<UsageDayDto> GetUsageAsync(string userName, int id, string? dateText, CancellationToken requestCt)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        using var cts = Link(requestCt);
        var ct = cts.Token;
        var sub = await LoadOwnedAsync(userName, id, ct);

        var comps = await Run(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id },
            cancellationToken: ct));

        var result = new List<ComponentUsageDto>();
        foreach (var sc in comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var entries = new Dictionary<long, UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) throw new BillingException(502, "Too many usage records to read completely.");
                var batch = await Run(() => _client.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = sc!.ComponentId!.Value,
                        // Maxio reads each date as midnight in the site's zone; until_date is inclusive.
                        SinceDate = new DateTimeOffset(day, TimeSpan.Zero),
                        UntilDate = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero),
                        Page = page,
                        PerPage = PerPage
                    }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u == null) continue;
                    // keep only usages recorded on the requested calendar day (site zone, as returned by Maxio)
                    if (u.CreatedAt is DateTimeOffset at && at.Date != day.Date) continue;
                    var qty = ReadQuantity(u);
                    var key = u.Id ?? -(entries.Count + 1);
                    entries[key] = new UsageEntryDto(u.Id, qty, u.Memo, u.CreatedAt);
                }
                if (batch.Count < PerPage) break;
            }
            result.Add(new ComponentUsageDto(sc!.ComponentId!.Value, sc.Name, sc.UnitName,
                entries.Values.Sum(e => e.Quantity), entries.Values.ToList()));
        }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "calendar day in the billing site's time zone", result);
    }

    private static decimal ReadQuantity(Usage u)
    {
        var q = u.Quantity;
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        if (q.TryGetUnknown(out var raw) && raw.ValueKind == System.Text.Json.JsonValueKind.Number && raw.TryGetDecimal(out var n)) return n;
        return 0;
    }

    // ---------------------------------------------------------------- admin: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken requestCt)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        using var cts = Link(requestCt);
        var ct = cts.Token;

        Subscription sub;
        try
        {
            sub = (await _client.Subscriptions.ReadSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id },
                cancellationToken: ct)).Subscription ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        catch (ApiException ex) { throw Fail((int)ex.StatusCode, null); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing system did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "The billing system is unreachable.", ex); }
        catch (AuthSchemeException ex) { throw new BillingException(502, "The billing system is not available.", ex); }

        if (sub.Product?.ProductFamily?.Handle is not { } fh || !FamilyHandle.IsMatch(fh))
            throw new BillingException(404, "Subscription not found.");
        if (!Is(sub.State, SubscriptionState.Active) && !Is(sub.State, SubscriptionState.Trialing) && !Is(sub.State, SubscriptionState.PastDue))
            throw new BillingException(409, $"The next billing date of a '{sub.State?.Value}' subscription cannot be set.");

        var anchor = sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt
            ?? throw new BillingException(409, "The subscription has no upcoming billing date.");
        var today = DateTimeOffset.UtcNow.ToOffset(anchor.Offset).Date;
        if (day.Date <= today)
            throw new BillingException(422, "The next billing date must be in the future.");

        // keep the time of day and offset Maxio already uses for this subscription (the site's zone)
        var target = new DateTimeOffset(day.Date + anchor.TimeOfDay, anchor.Offset);
        var r = await Run<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: ct),
            e => e.Match(l => ErrList(l.Errors), raw => RawText(raw)));
        var after = await ReloadAsync(id, ct);
        var effective = after.NextAssessmentAt ?? after.CurrentPeriodEndsAt;
        if (effective == null || effective.Value.Date != day.Date)
            throw new BillingException(502, "The billing system did not apply the requested date.");
        _ = r;
        _log.LogInformation("Maxio: subscription {Id} next billing set to {Date}", id, day.ToString("yyyy-MM-dd"));
        return await ToDto(after, ct);
    }

    // ---------------------------------------------------------------- single flight

    private static async Task<T> SingleFlight<T>(string key, Func<Task<T>> work)
    {
        var lazy = InFlight.GetOrAdd(key, _ => new Lazy<Task<object>>(async () => (object)(await work())!));
        try
        {
            return (T)await lazy.Value;
        }
        finally
        {
            InFlight.TryRemove(new KeyValuePair<string, Lazy<Task<object>>>(key, lazy));
        }
    }
}
