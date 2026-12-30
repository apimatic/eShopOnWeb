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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MaxioInvoices = MaxioAdvancedBilling.Requests.Invoices;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, string? Currency, int BrandId, string Brand);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id, string? State, string? PlanHandle, string? PlanName, string? Reference, long? BalanceInCents,
    bool Paid, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt,
    string? Warning = null);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, int Entries);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

/// <summary>All Maxio-facing logic of the billing endpoints. Maxio is the system of record: nothing is stored locally.</summary>
public class MaxioBillingService
{
    private const int MaxPages = 25;
    private const int PerPage = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    // Maxio allows only a few concurrent calls per site.
    private static readonly SemaphoreSlim Gate = new(4, 4);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, Converge converge, IRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _converge = converge;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error boundary

    /// <summary>Runs one SDK call, converting every SDK failure into a <see cref="BillingException"/>.</summary>
    private async Task<T> Run<T, TError>(Func<CancellationToken, Task<T>> call, Func<TError, string?>? detail = null,
        int unprocessable = 422, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var cts = new CancellationTokenSource(Budget);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token);
            return await call(linked.Token);
        }
        catch (ApiException<TError> ex)
        {
            var text = detail?.Invoke(ex.Error);
            if (string.IsNullOrWhiteSpace(text) && ex.Error is RawError raw)
                text = Truncate(raw.ReadAsString());
            throw Translate(ex.StatusCode, text, unprocessable, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", (int)ex.StatusCode);
            if ((int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500)
                throw Translate(ex.StatusCode, null, unprocessable, ex);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or refused");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
        finally { Gate.Release(); }
    }

    private BillingException Translate(HttpStatusCode status, string? text, int unprocessable, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered {Status}: {Detail}", code, text);
        var reason = string.IsNullOrWhiteSpace(text) ? $"The billing system refused the request ({code})." : text;
        return code switch
        {
            401 or 403 => new BillingException(502, "The billing system is not available.", inner),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", inner),
            404 => new BillingException(404, reason, inner),
            422 => new BillingException(unprocessable, reason, inner),
            >= 400 and < 500 => new BillingException(409, reason, inner),
            _ => new BillingException(502, "The billing system failed to process the request.", inner)
        };
    }

    private static string? Truncate(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private static string? ListDetail(ErrorListResponseModel? m) => m is null ? null : string.Join("; ", m.Errors);

    private static string? MapDetail(ErrorArrayMapResponseModel? m) =>
        m?.Errors is null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    // ---------------------------------------------------------------- shared reads

    private sealed record Catalog(List<(Product Product, CatalogBrand Brand)> Offered, bool Truncated);

    private async Task<Site> ReadSite(CancellationToken ct) =>
        (await Run<SiteResponse, RawError>(c => _client.Sites.ReadSite(cancellationToken: c), ct: ct)).Site;

    /// <summary>The single definition of an offered plan: live, no card needed, in a family named like a catalog brand.</summary>
    private async Task<Catalog> ReadCatalog(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var offered = new List<(Product, CatalogBrand)>();
        var truncated = false;
        var pages = 0;
        while (true)
        {
            if (pages++ >= MaxPages) { truncated = true; break; }
            var page = await Run<IReadOnlyList<ProductResponse>, RawError>(
                c => _client.Products.ListProducts(new ListProductsRequest { Page = pages, PerPage = PerPage }, cancellationToken: c), ct: ct);
            if (page.Count == 0) break;
            foreach (var item in page)
            {
                var p = item.Product;
                if (p is null || p.ArchivedAt is not null || p.RequireCreditCard == true) continue;
                var familyName = p.ProductFamily?.Name?.Trim();
                var brand = brands.FirstOrDefault(b => string.Equals(b.Brand.Trim(), familyName, StringComparison.OrdinalIgnoreCase));
                if (brand is null || p.Id is null || p.Handle is null) continue;
                offered.Add((p, brand));
            }
            if (page.Count < PerPage) break;
        }
        return new Catalog(offered, truncated);
    }

    private static PlanDto ToDto(Product p, CatalogBrand brand) =>
        new(p.Id!.Value, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m, null, brand.Id, brand.Brand);

    public async Task<PlansResponse> ListPlans(CancellationToken ct)
    {
        var catalog = await ReadCatalog(ct);
        return new PlansResponse(catalog.Offered.Select(o => ToDto(o.Product, o.Brand)).ToList(), catalog.Truncated);
    }

    private async Task<Product> FindOfferedPlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var catalog = await ReadCatalog(ct);
        var match = catalog.Offered.FirstOrDefault(o => string.Equals(o.Product.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match.Product is not null) return match.Product;
        if (catalog.Truncated) throw new BillingException(503, "The plan list is too long to check right now.");
        throw new BillingException(404, $"'{handle}' is not a plan you can subscribe to.");
    }

    // ---------------------------------------------------------------- customer & ownership

    private async Task<Customer> ResolveCustomer(string userName, CancellationToken ct)
    {
        var response = await _converge.Once<CustomerResponse>($"customer:{userName}",
            async c =>
            {
                try
                {
                    return await Run<CustomerResponse, RawError>(
                        x => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: x), ct: c);
                }
                catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
            },
            async c =>
            {
                var user = await _users.FindByNameAsync(userName);
                var email = user?.Email;
                if (string.IsNullOrWhiteSpace(email)) throw new BillingException(400, "Your account has no email address, so it cannot be billed.");
                var first = userName.Contains('@') ? userName[..userName.IndexOf('@')] : userName;
                return await Run<CustomerResponse, CreateCustomerError>(
                    x => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = userName }
                        }
                    }, cancellationToken: x),
                    e => e.TryGetCustomerErrorResponseModel(out var m) ? m.ToString() : null, ct: c);
            }, ct);
        return response.Customer ?? throw new BillingException(502, "The billing system returned no customer.");
    }

    private async Task<Subscription> ReadSubscriptionRaw(int id, CancellationToken ct)
    {
        var r = await Run<SubscriptionResponse, RawError>(
            c => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct: ct);
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    private async Task<Subscription> LoadSubscription(int id, string? owner, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadSubscriptionRaw(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (owner is not null && !string.Equals(sub.Customer?.Reference, owner, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    // ---------------------------------------------------------------- features 2, 3

    private static string SubscriptionKey(string user, string handle) => $"eshop:{user}:{handle}";

    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct)
    {
        var plan = await FindOfferedPlanByHandle(planHandle, ct);
        var customer = await ResolveCustomer(userName, ct);
        var key = SubscriptionKey(userName, plan.Handle!);
        var site = await ReadSite(ct);
        var created = await _converge.Once<Subscription>($"subscription:{key}",
            async c =>
            {
                var list = await Run<IReadOnlyList<SubscriptionResponse>, RawError>(
                    x => _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: x), ct: c);
                return list.Select(s => s.Subscription).FirstOrDefault(s => s?.Reference == key);
            },
            async c =>
            {
                var r = await Run<SubscriptionResponse, CreateSubscriptionError>(
                    x => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customer.Id,
                                Reference = key,
                                PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice
                            }
                        }
                    }, cancellationToken: x),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null, ct: c);
                return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
            }, ct);
        return await ToDto(created, ct);
    }

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is null) throw new BillingException(502, "The billing system did not report the balance.");
        if (sub.BalanceInCents > 0) return false;
        var site = await ReadSite(ct);
        if (site.RelationshipInvoicingEnabled != true) return true;
        for (var page = 1; page <= 5; page++)
        {
            var p = page;
            var r = await Run<ListInvoicesResponse, RawError>(
                c => _client.Invoices.ListInvoices(new MaxioInvoices.ListInvoicesRequest
                {
                    SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = p, PerPage = PerPage
                }, cancellationToken: c), ct: ct);
            foreach (var inv in r.Invoices)
            {
                if (inv.SubscriptionId == sub.Id && inv.Status == InvoiceStatus.Open
                    && decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (r.Invoices.Count < PerPage) return true;
        }
        throw new BillingException(503, "Could not determine whether the subscription is paid right now.");
    }

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct, string? warning = null) =>
        new(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.Reference, s.BalanceInCents,
            await IsPaid(s, ct), s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt, warning);

    public async Task<SubscriptionDto> GetSubscription(string userName, int id, CancellationToken ct) =>
        await ToDto(await LoadSubscription(id, userName, ct), ct);

    // ---------------------------------------------------------------- features 4, 5, 6

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State is not null && states.Any(x => s.State == x);

    /// <summary>Runs a state change; if Maxio refuses or the outcome is unknown, answers with what Maxio holds when the goal is reached.</summary>
    private async Task<SubscriptionDto> Transition(string userName, int id, Func<Subscription, bool> alreadyDone,
        Func<Subscription, string?> refusal, Func<Subscription, CancellationToken, Task> write, Func<Subscription, bool> goalReached,
        CancellationToken ct, Func<Subscription, string?>? warn = null)
    {
        return await _converge.Turn($"sub-transition:{id}", async () =>
        {
            var sub = await LoadSubscription(id, userName, ct);
            if (alreadyDone(sub)) return await ToDto(sub, ct);
            var why = refusal(sub);
            if (why is not null) throw new BillingException(409, why);
            try { await write(sub, ct); }
            catch (BillingException ex) when (ex.StatusCode != 401 && ex.StatusCode != 403)
            {
                var now = await LoadSubscription(id, userName, ct);
                if (goalReached(now)) return await ToDto(now, ct);
                throw;
            }
            var after = await LoadSubscription(id, userName, ct);
            return await ToDto(after, ct, warn?.Invoke(after));
        }, ct);
    }

    public Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct) =>
        Transition(userName, id,
            s => Is(s, SubscriptionState.OnHold),
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing) ? null : $"A subscription that is {s.State?.Value} cannot be paused.",
            async (s, c) => await Run<SubscriptionResponse, PauseSubscriptionError>(
                x => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null, 409, c),
            s => Is(s, SubscriptionState.OnHold), ct);

    public Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct) =>
        Transition(userName, id,
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
            s => Is(s, SubscriptionState.OnHold) ? null
                : Is(s, SubscriptionState.Canceled) ? "A canceled subscription cannot be resumed; restart it instead."
                : $"A subscription that is {s.State?.Value} cannot be resumed.",
            async (s, c) => await Run<SubscriptionResponse, ResumeSubscriptionError>(
                x => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null, 409, c),
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing), ct);

    public Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct) =>
        Transition(userName, id,
            s => Is(s, SubscriptionState.Canceled),
            s => Is(s, SubscriptionState.Expired) ? "An expired subscription cannot be canceled." : null,
            async (s, c) => await Run<SubscriptionResponse, CancelSubscriptionError>(
                x => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                e => e.TryGetCancelSubscriptionErrorResponse(out var m) ? m.ToString() : null, 409, c),
            s => Is(s, SubscriptionState.Canceled), ct);

    public Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct) =>
        Transition(userName, id,
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing),
            s => Is(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded) ? null
                : Is(s, SubscriptionState.OnHold) ? "A paused subscription cannot be restarted; resume it instead."
                : $"A subscription that is {s.State?.Value} cannot be restarted.",
            async (s, c) => await Run<SubscriptionResponse, ReactivateSubscriptionError>(
                x => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true }
                }, cancellationToken: x),
                e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null, 409, c),
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing), ct);

    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken ct)
    {
        var target = await FindOfferedPlanByHandle(planHandle, ct);
        var targetHandle = target.Handle!;
        return await Transition(userName, id,
            s => s.Product?.Handle == targetHandle,
            s => null,
            async (s, c) =>
            {
                if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
                    await Run<SubscriptionResponse, MigrateSubscriptionProductError>(
                        x => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = targetHandle, PreservePeriod = true, IncludeTrial = false, IncludeCoupons = true
                                }
                            }
                        }, cancellationToken: x),
                        e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null, 409, c);
                else
                    await Run<SubscriptionResponse, UpdateSubscriptionError>(
                        x => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = targetHandle } }
                        }, cancellationToken: x),
                        e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null, 409, c);
            },
            s => s.Product?.Handle == targetHandle, ct);
    }

    // ---------------------------------------------------------------- feature 7

    public async Task<UsageResponse> GetUsage(string userName, int id, DateOnly date, CancellationToken ct)
    {
        await LoadSubscription(id, userName, ct);
        var comps = await Run<IReadOnlyList<SubscriptionComponentResponse>, RawError>(
            c => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id, InUse = true }, cancellationToken: c), ct: ct);
        var metered = comps.Select(c => c.Component)
            .Where(c => c is { ComponentId: not null } && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt is null)
            .ToList();

        var since = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(date.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var result = new List<UsageComponentDto>();
        var truncated = false;
        foreach (var comp in metered)
        {
            decimal total = 0;
            var entries = 0;
            var pages = 0;
            while (true)
            {
                if (pages++ >= MaxPages) { truncated = true; break; }
                var page = await Run<IReadOnlyList<MaxioAdvancedBilling.Models.UsageResponse>, RawError>(
                    c => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdCloneComponentPricePoint.Int(comp!.ComponentId!.Value),
                        SinceDate = since, UntilDate = until, Page = pages, PerPage = PerPage
                    }, cancellationToken: c), ct: ct);
                if (page.Count == 0) break;
                foreach (var u in page.Select(x => x.Usage))
                {
                    if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != date) continue;
                    entries++;
                    total += QuantityOf(u.Quantity);
                }
                if (page.Count < PerPage) break;
            }
            result.Add(new UsageComponentDto(comp!.ComponentId!.Value, comp.Name, comp.UnitName, total, entries));
        }
        return new UsageResponse(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(QuantityAllocationPreviewItem? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- feature 8

    private static string Slug(string s)
    {
        var chars = s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var slug = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length > 60 ? slug[..60] : slug;
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal monthlyPrice, int brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice) throw new BillingException(400, "The monthly price must be positive with at most two decimals.");
        var brand = await _brands.GetByIdAsync(brandId, ct) ?? throw new BillingException(400, $"Brand {brandId} is not in the shop catalog.");
        var cents = (long)decimal.Round(monthlyPrice * 100, 0);
        name = name.Trim();

        var family = await _converge.Once<ProductFamily>($"family:{brand.Brand}",
            async c =>
            {
                var all = await Run<IReadOnlyList<ProductFamilyResponse>, RawError>(
                    x => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: x), ct: c);
                return all.Select(f => f.ProductFamily).FirstOrDefault(f => f?.ArchivedAt is null && f?.Name is not null
                    && string.Equals(f.Name.Trim(), brand.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
            },
            async c =>
            {
                var r = await Run<ProductFamilyResponse, CreateProductFamilyError>(
                    x => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand } }
                    }, cancellationToken: x),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null, ct: c);
                return r.ProductFamily ?? throw new BillingException(502, "The billing system returned no product family.");
            }, ct);

        var handle = $"plan-{brand.Id}-{Slug(name)}";
        var product = await _converge.Once<Product>($"product:{handle}",
            async c =>
            {
                try
                {
                    var r = await Run<ProductResponse, RawError>(
                        x => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: x), ct: c);
                    return r.Product;
                }
                catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
            },
            async c =>
            {
                var r = await Run<ProductResponse, CreateProductError>(
                    x => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name, Description = name, Handle = handle, PriceInCents = cents,
                                Interval = 1, IntervalUnit = IntervalUnit.Month, RequireCreditCard = false
                            }
                        }
                    }, cancellationToken: x),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null, ct: c);
                return r.Product ?? throw new BillingException(502, "The billing system returned no product.");
            }, ct);

        if (product.PriceInCents != cents || product.ProductFamily?.Id != family.Id)
            throw new BillingException(409, $"A plan named '{name}' already exists for brand '{brand.Brand}' with different terms.");
        return ToDto(product, brand);
    }

    // ---------------------------------------------------------------- feature 9

    public async Task<object> SetCurrencyPrice(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw new BillingException(400, "currency must be a three-letter ISO code.");
        currency = currency.Trim().ToUpperInvariant();
        if (price <= 0) throw new BillingException(400, "price must be positive.");
        if (decimal.Round(price, 2) != price) throw new BillingException(400, "price may have at most two decimals.");

        var catalog = await ReadCatalog(ct);
        var plan = catalog.Offered.FirstOrDefault(o => o.Product.Id == planId).Product;
        if (plan is null)
            throw catalog.Truncated ? new BillingException(503, "The plan list is too long to check right now.") : new BillingException(404, $"Plan {planId} not found.");
        var site = await ReadSite(ct);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the site's primary currency; the plan's own price already uses it.");
        var pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");

        async Task<CurrencyPrice?> Existing(CancellationToken c)
        {
            var r = await Run<ProductPricePointResponse, RawError>(
                x => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = ProductId.Int(planId),
                    PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
                    CurrencyPrices = true
                }, cancellationToken: x), ct: c);
            return r.PricePoint.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }

        var found = await Existing(ct);
        var key = $"currency-price:{planId}:{currency}";
        var final = await _converge.Once<CurrencyPrice>(key,
            async c =>
            {
                var e = await Existing(c);
                return e is not null && e.Price == (double)price ? e : null;
            },
            async c =>
            {
                var e = await Existing(c);
                if (e?.Id is { } existingId)
                {
                    var u = await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        x => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price }]
                            }
                        }, cancellationToken: x),
                        e2 => e2.TryGetErrorArrayMapResponseModel(out var m) ? MapDetail(m) : null, ct: c);
                    return u.CurrencyPrices.FirstOrDefault(p => p.Id == existingId) ?? e;
                }
                var r = await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    x => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            // The create contract takes whole units; any fraction is applied by the update below.
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Round(price, 0), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: x),
                    e2 => e2.TryGetErrorArrayMapResponseModel(out var m) ? MapDetail(m) : null, ct: c);
                var created = r.CurrencyPrices.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase))
                       ?? throw new BillingException(502, "The billing system returned no currency price.");
                if (created.Price == (double)price || created.Id is not { } newId) return created;
                var fixedUp = await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    x => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = newId, Price = (double)price }] }
                    }, cancellationToken: x),
                    e2 => e2.TryGetErrorArrayMapResponseModel(out var m) ? MapDetail(m) : null, ct: c);
                return fixedUp.CurrencyPrices.FirstOrDefault(p => p.Id == newId) ?? created;
            }, ct);

        return new { planId, currency, price = final.Price, formattedPrice = final.FormattedPrice, updated = found is not null };
    }

    // ---------------------------------------------------------------- feature 10

    public async Task<object> SetNextBillingDate(int id, DateOnly date, CancellationToken ct)
    {
        var sub = await LoadSubscription(id, null, ct);
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure))
            throw new BillingException(409, $"A subscription that is {sub.State?.Value} is not being billed, so it has no next billing date to set.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date <= today) throw new BillingException(400, "The next billing date must be after today.");
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);

        bool Matches(Subscription s) =>
            (s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == date)
            || (s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.ToOffset(offset).DateTime) == date);

        var result = await _converge.Turn($"sub-transition:{id}", async () =>
        {
            var current = await LoadSubscription(id, null, ct);
            if (Matches(current)) return current;
            try
            {
                await Run<SubscriptionResponse, UpdateSubscriptionError>(
                    c => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, cancellationToken: c),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListDetail(m) : null, 409, ct);
            }
            catch (BillingException ex) when (ex.StatusCode != 401 && ex.StatusCode != 403)
            {
                var again = await LoadSubscription(id, null, ct);
                if (Matches(again)) return again;
                throw;
            }
            return await LoadSubscription(id, null, ct);
        }, ct);

        if (!Matches(result))
            throw new BillingException(502, "The billing system accepted the request but did not report the new next billing date.");
        return new
        {
            subscriptionId = id,
            nextBillingDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            currentPeriodEndsAt = result.CurrentPeriodEndsAt,
            nextAssessmentAt = result.NextAssessmentAt,
            state = result.State?.Value,
            note = result.PaymentCollectionMethod == CollectionMethod.Automatic
                ? "The subscriber is charged on that date."
                : "The subscriber is invoiced on that date (no card on file to charge)."
        };
    }
}
