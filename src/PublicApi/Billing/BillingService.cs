using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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

/// <summary>All Maxio-backed subscription logic. Every public method answers a <see cref="BillingException"/> for a request the app cannot carry out.</summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxProductPages = 50;
    private const int MaxInvoicePages = 25;
    private const int MaxUsagePages = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private static readonly HashSet<string> BillingStates = new(StringComparer.OrdinalIgnoreCase)
        { "active", "trialing", "past_due", "soft_failure", "assessing", "pending" };

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ClaimStore _claims;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ClaimStore claims, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _brands = brands;
        _users = users;
        _claims = claims;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    private async Task<T> Guard<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        var capture = new ErrorCapture();
        ErrorCapture.Current.Value = capture;
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio refused {Method} {Uri}: HTTP {Status} {Reason}", ex.Method, ex.RequestUri, (int)ex.StatusCode, capture.Body);
            throw MaxioErrors.Map(ex, capture);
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
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new BillingException(502, "The billing provider is not available to the shop right now.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider did not answer in time.", ex);
        }
    }

    private static string Slug(string value)
    {
        var s = Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "x" : s;
    }

    private async Task<T> Claimed<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        if (!await _claims.TryClaimAsync(key, ct))
            throw new BillingException(409, "The same request is already being processed. Try again once it has finished.");
        try
        {
            return await work();
        }
        finally
        {
            await _claims.ReleaseAsync(key);
        }
    }

    private static string StateOf(Subscription s) => s.State?.Value ?? string.Empty;

    private static SubscriptionDto Basic(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PlanId = s.Product?.Id,
        NextBillingAt = s.NextAssessmentAt,
        CanceledAt = s.CanceledAt,
    };

    // ---------------------------------------------------------------- plans

    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlansCore(CancellationToken ct)
    {
        var brandNames = (await _brands.ListAsync(ct)).Select(b => b.Brand).ToList();
        var brandSet = new HashSet<string>(brandNames.Select(b => b.Trim()), StringComparer.OrdinalIgnoreCase);

        var families = await _maxio.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        var offeredFamilies = families
            .Select(f => f.ProductFamily)
            .Where(f => f?.Id != null && f.Name != null && brandSet.Contains(f.Name.Trim()))
            .ToDictionary(f => f!.Id!.Value, f => f!.Name!);

        var plans = new List<PlanDto>();
        var truncated = false;
        if (offeredFamilies.Count == 0) return (plans, false);

        for (var page = 1; ; page++)
        {
            if (page > MaxProductPages) { truncated = true; break; }
            var products = await _maxio.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            foreach (var pr in products)
            {
                var p = pr.Product;
                if (p.ArchivedAt != null || p.ProductFamily?.Id is not { } famId || !offeredFamilies.TryGetValue(famId, out var brand)) continue;
                plans.Add(new PlanDto
                {
                    Id = p.Id ?? 0,
                    Handle = p.Handle,
                    Name = p.Name,
                    Brand = brand,
                    MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                    DefaultPricePointId = p.DefaultProductPricePointId,
                });
            }
            if (products.Count < PageSize) break;
        }
        return (plans, truncated);
    }

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken ct) => Guard(async t =>
    {
        var (plans, truncated) = await OfferedPlansCore(t);
        return new ListPlansResponse { Plans = plans, Truncated = truncated };
    }, ct);

    /// <summary>Invariant: a plan the caller names must be one this shop offers (not merely a product that exists in Maxio).</summary>
    private async Task<PlanDto> FindOffered(Func<PlanDto, bool> match, string what, CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlansCore(ct);
        var plan = plans.FirstOrDefault(match);
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the requested plan right now.");
        throw new BillingException(404, $"No plan {what} is offered.");
    }

    // ---------------------------------------------------------------- subscriptions

    /// <summary>Reads the subscription and requires it to belong to the caller (customer reference == JWT name).</summary>
    private async Task<Subscription> LoadOwned(int subscriptionId, string userName, CancellationToken ct)
    {
        var s = await LoadAny(subscriptionId, ct);
        if (!string.Equals(s.Customer?.Reference, userName, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private async Task<Subscription> LoadAny(int subscriptionId, CancellationToken ct)
    {
        var r = await _maxio.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        var dto = Basic(s);
        var owedCents = Math.Max(s.BalanceInCents ?? 0, 0);
        decimal openDue = 0;
        var complete = true;
        for (var page = 1; ; page++)
        {
            if (page > MaxInvoicePages) { complete = false; break; }
            var r = await _maxio.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PageSize,
            }, cancellationToken: ct);
            foreach (var inv in r.Invoices.Where(i => i.SubscriptionId == null || i.SubscriptionId == s.Id))
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due))
                    openDue += due;
            if (r.Invoices.Count < PageSize) break;
        }
        dto.BalanceDue = Math.Max(owedCents / 100m, openDue);
        dto.PaidCheckComplete = complete;
        dto.Paid = owedCents <= 0 && openDue <= 0 && complete;
        return dto;
    }

    public Task<SubscriptionDto> GetAsync(string user, int id, CancellationToken ct) => Guard(async t =>
        await ToDto(await LoadOwned(id, user, t), t), ct);

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var handle = planHandle.Trim();
        return Guard(async t =>
        {
            var plan = await FindOffered(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase), $"with handle '{handle}'", t);
            return await Claimed($"subscribe:{user.ToLowerInvariant()}:{plan.Handle}", async () =>
            {
                var customerId = await EnsureCustomer(user, t);
                var site = await _maxio.Sites.ReadSite(cancellationToken: t);
                var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
                var reference = Guid.NewGuid().ToString("N");
                Subscription? created;
                try
                {
                    var r = await _maxio.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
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
                    }, cancellationToken: t);
                    created = r.Subscription;
                }
                catch (SdkConnectionException)
                {
                    // The write may have landed: settle by looking it up with the reference this request carried.
                    created = await FindByReference(reference, t);
                    if (created == null)
                        throw new BillingException(504, "The billing provider did not confirm the subscription; nothing was created.");
                }
                if (created?.Id == null) throw new BillingException(502, "The billing provider did not return the new subscription.");
                _logger.LogInformation("Subscribed {User} to {Plan}: subscription {Id}", user, plan.Handle, created.Id);
                return await ToDto(await LoadAny(created.Id.Value, t), t);
            }, t);
        }, ct);
    }

    private async Task<Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(string user, CancellationToken ct)
    {
        try
        {
            var existing = await _maxio.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct);
            if (existing.Customer?.Id is { } id) return id;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404)
        {
        }

        var identity = await _users.FindByNameAsync(user);
        var email = identity?.Email;
        if (string.IsNullOrWhiteSpace(email)) email = user.Contains('@') ? user : $"{Slug(user)}@example.com";
        var local = user.Contains('@') ? user[..user.IndexOf('@')] : user;
        try
        {
            var created = await _maxio.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local, LastName = "eShopOnWeb", Email = email, Reference = user },
                },
            }, cancellationToken: ct);
            return created.Customer?.Id ?? throw new BillingException(502, "The billing provider did not return the new customer.");
        }
        catch (Exception ex) when (ex is SdkConnectionException || (ex is ApiException api && (int)api.StatusCode is 422 or 400))
        {
            // unknown outcome, or a concurrent request created the same customer first: re-read by reference
            var found = await _maxio.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct);
            return found.Customer?.Id ?? throw new BillingException(504, "The billing provider did not confirm the customer.");
        }
    }

    // pause / resume / cancel / restart ------------------------------------------------

    private Task<SubscriptionDto> Transition(string user, int id, Func<CancellationToken, Task<SubscriptionResponse>> call,
        Func<string, bool> settled, bool settleOnRefusal, CancellationToken ct) => Guard(async t =>
    {
        await LoadOwned(id, user, t);
        try
        {
            await call(t);
        }
        catch (SdkConnectionException)
        {
            var result = await LoadAny(id, t);
            if (!settled(StateOf(result)))
                throw new BillingException(504, "The billing provider did not confirm the change; the subscription is unchanged.");
        }
        catch (ApiException ex) when (settleOnRefusal && (int)ex.StatusCode is >= 400 and < 500)
        {
            // a resent request after the first one already landed is refused as "already done"
            var result = await LoadAny(id, t);
            if (!settled(StateOf(result))) throw;
        }
        return await ToDto(await LoadAny(id, t), t);
    }, ct);

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken ct) => Transition(user, id,
        t => _maxio.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
        st => st == "on_hold", false, ct);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken ct) => Transition(user, id,
        t => _maxio.SubscriptionStatus.ResumeSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
        st => st != "on_hold", false, ct);

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken ct) => Transition(user, id,
        t => _maxio.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
        st => st == "canceled", true, ct);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken ct) => Transition(user, id,
        t => Reactivate(id, t),
        st => st is "active" or "trialing", true, ct);

    private Task<SubscriptionResponse> Reactivate(int id, CancellationToken ct) =>
        _maxio.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true },
        }, cancellationToken: ct);

    // switch -------------------------------------------------------------------------

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var handle = planHandle.Trim();
        return Guard(async t =>
        {
            var plan = await FindOffered(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase), $"with handle '{handle}'", t);
            var current = await LoadOwned(id, user, t);
            return await Claimed($"switch:{id}", async () =>
            {
                var state = StateOf(current);
                    if (state is "active" or "trialing")
                    {
                      try
                      {
                        await _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                            },
                        }, cancellationToken: t);
                      }
                      catch (SdkConnectionException)
                      {
                        // outcome unknown: the re-read below settles it
                      }
                    }
                    else
                    {
                        try { await ChangeProduct(id, plan.Handle!, t); }
                        catch (SdkConnectionException) { /* outcome unknown: the re-read below settles it */ }
                        if (state == "canceled")
                        {
                            // the subscriber must end up on the new plan and billed on it, so the restart always follows the change
                            try { await Reactivate(id, t); }
                            catch (SdkConnectionException) { /* settled by the re-read below */ }
                        }
                    }
                var after = await LoadAny(id, t);
                if (state == "canceled" && StateOf(after) == "canceled")
                    throw new BillingException(502, "The subscription was moved to the requested plan but could not be restarted.");
                if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                    throw new BillingException(502, "The billing provider did not move the subscription to the requested plan.");
                return await ToDto(after, t);
            }, t);
        }, ct);
    }

    private Task ChangeProduct(int id, string handle, CancellationToken ct) =>
        _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest
            {
                Subscription = new UpdateSubscription { ProductHandle = handle, ProductChangeDelayed = false },
            },
        }, cancellationToken: ct);

    // usage --------------------------------------------------------------------------

    public Task<UsageResponse> UsageAsync(string user, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        return Guard(async t =>
        {
            await LoadOwned(id, user, t);
            var result = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

            var components = await _maxio.SubscriptionComponents.ListSubscriptionComponents(
                new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);

            var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
            foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
            {
                var dto = new ComponentUsageDto
                {
                    ComponentId = c!.ComponentId!.Value,
                    ComponentHandle = c.ComponentHandle,
                    ComponentName = c.Name,
                    UnitName = c.UnitName,
                };
                for (var page = 1; ; page++)
                {
                    if (page > MaxUsagePages) { result.Truncated = true; break; }
                    var usages = await _maxio.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c.ComponentId.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: t);
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u.CreatedAt is not { } at || at.Date != day.Date) continue;
                        dto.Usages.Add(new UsageEntryDto { Id = u.Id, Quantity = QuantityOf(u.Quantity), Memo = u.Memo, RecordedAt = at });
                    }
                    if (usages.Count < PageSize) break;
                }
                dto.TotalQuantity = dto.Usages.Sum(u => u.Quantity);
                result.Components.Add(dto);
            }
            return result;
        }, ct);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice < 0) throw new BillingException(400, "monthlyPrice must not be negative.");
        if (string.IsNullOrWhiteSpace(req.Brand) && req.BrandId == null) throw new BillingException(400, "brand is required.");
        var name = req.Name.Trim();
        var cents = decimal.Round(req.MonthlyPrice * 100m, 0, MidpointRounding.AwayFromZero);
        if (cents > int.MaxValue) throw new BillingException(400, "monthlyPrice is out of range.");

        return Guard(async t =>
        {
            var brands = await _brands.ListAsync(t);
            var brand = req.BrandId != null
                ? brands.FirstOrDefault(b => b.Id == req.BrandId)
                : brands.FirstOrDefault(b => string.Equals(b.Brand.Trim(), req.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (brand == null) throw new BillingException(400, "brand must be one of the brands in the shop's catalog.");

            return await Claimed($"plan:{brand.Id}:{Slug(name)}", async () =>
            {
                var families = await _maxio.ProductFamilies.ListProductFamilies(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t);
                var family = families.Select(f => f.ProductFamily)
                    .FirstOrDefault(f => f?.Id != null && string.Equals(f.Name?.Trim(), brand.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
                int? familyId = family?.Id;
                if (familyId == null)
                {
                    var familyHandle = $"brand-{Slug(brand.Brand)}";
                    try
                    {
                        var createdFamily = await _maxio.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest
                            {
                                ProductFamily = new CreateProductFamily { Name = brand.Brand.Trim(), Handle = familyHandle },
                            },
                        }, cancellationToken: t);
                        familyId = createdFamily.ProductFamily?.Id;
                    }
                    catch (Exception ex) when (ex is SdkConnectionException || (ex is ApiException api && (int)api.StatusCode is 422 or 400))
                    {
                        // unknown outcome, or a concurrent plan for the same brand created the family first: re-list
                        var again = await _maxio.ProductFamilies.ListProductFamilies(
                            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t);
                        familyId = again.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == familyHandle)?.Id;
                    }
                    if (familyId == null) throw new BillingException(502, "The billing provider did not confirm the brand's product family.");
                }

                var handle = $"{Slug(brand.Brand)}-{Slug(name)}";
                ProductResponse product;
                try
                {
                    product = await _maxio.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                    {
                        ProductFamilyId = familyId.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name,
                                Handle = handle,
                                Description = name,
                                PriceInCents = (long)cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            },
                        },
                    }, cancellationToken: t);
                }
                catch (SdkConnectionException)
                {
                    try
                    {
                        product = await _maxio.Products.ReadProductByHandle(
                            new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t);
                    }
                    catch (ApiException ex) when ((int)ex.StatusCode == 404)
                    {
                        throw new BillingException(504, "The billing provider did not confirm the plan; nothing was created.");
                    }
                }
                var p = product.Product;
                _logger.LogInformation("Created plan {Handle} (product {Id}) under brand {Brand}", p.Handle, p.Id, brand.Brand);
                return new PlanDto
                {
                    Id = p.Id ?? 0,
                    Handle = p.Handle,
                    Name = p.Name,
                    Brand = brand.Brand,
                    MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value,
                    DefaultPricePointId = p.DefaultProductPricePointId,
                };
            }, t);
        }, ct);
    }

    public Task<CurrencyPricesResponse> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        var currency = req.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || !Regex.IsMatch(currency, "^[A-Z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (req.Price < 0) throw new BillingException(400, "price must not be negative.");
        if (req.Price != decimal.Truncate(req.Price) || req.Price > int.MaxValue)
            throw new BillingException(400, "price must be a whole number of currency units.");

        return Guard(async t =>
        {
            var plan = await FindOffered(p => p.Id == planId, $"with id {planId}", t);
            var pricePointId = plan.DefaultPricePointId
                ?? throw new BillingException(422, "The plan has no default price point to add a currency price to.");
            return await Claimed($"currency:{planId}:{currency}", async () =>
            {
                try
                {
                    var r = await _maxio.ProductPricePoints.CreateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices =
                                [
                                    new CreateProductCurrencyPrice { Currency = currency, Price = (int)req.Price, Role = CurrencyPriceRole.Baseline },
                                ],
                            },
                        }, cancellationToken: t);
                    return new CurrencyPricesResponse { PlanId = planId, CurrencyPrices = Map(r.CurrencyPrices) };
                }
                catch (SdkConnectionException)
                {
                    var pp = await _maxio.ProductPricePoints.ReadProductPricePoint(new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true,
                    }, cancellationToken: t);
                    var found = pp.PricePoint?.CurrencyPrices?.Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (found == null || found.Count == 0)
                        throw new BillingException(504, "The billing provider did not confirm the currency price; nothing was saved.");
                    return new CurrencyPricesResponse { PlanId = planId, CurrencyPrices = Map(found) };
                }
            }, t);
        }, ct);
    }

    private static List<CurrencyPriceDto> Map(IEnumerable<CurrencyPrice>? prices) =>
        (prices ?? []).Select(c => new CurrencyPriceDto
        {
            Currency = c.Currency,
            Price = c.Price == null ? null : (decimal)c.Price.Value,
            Role = c.Role?.Value,
        }).ToList();

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        return Guard(async t =>
        {
            var current = await LoadAny(id, t);
            if (!BillingStates.Contains(StateOf(current)))
                throw new BillingException(409, $"The subscriber is not billed while the subscription is {StateOf(current)}, so no billing date can be set.");

            // noon in the site's offset (taken from the subscription's current billing time) keeps the calendar day stable
            var offset = current.NextAssessmentAt?.Offset ?? current.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
            var target = new DateTimeOffset(day.Date.AddHours(12), offset);
            try
            {
                await _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                }, cancellationToken: t);
            }
            catch (SdkConnectionException)
            {
                // outcome unknown; the re-read below settles it
            }
            var after = await LoadAny(id, t);
            if (after.NextAssessmentAt?.Date != day.Date)
                throw new BillingException(502, "The billing provider did not confirm the new billing date.");
            _logger.LogInformation("Next billing date of subscription {Id} set to {Date}", id, day.ToString("yyyy-MM-dd"));
            return await ToDto(after, t);
        }, ct);
    }
}
