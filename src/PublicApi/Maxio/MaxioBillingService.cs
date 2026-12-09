using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>All calls to Maxio. Maxio is the system of record: nothing about plans or subscriptions is kept locally.</summary>
public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 20;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, MaxioClaimStore claims,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    public static string BrandHandle(int brandId) => $"eshop-brand-{brandId}";

    // ---------------------------------------------------------------- error boundary

    private static string Join(IEnumerable<string>? errors) =>
        errors == null ? string.Empty : string.Join("; ", errors);

    private static string FromList(ErrorListResponse1? l) => l == null ? string.Empty : Join(l.Errors);

    private static BillingException Refused(int status, string? detail)
    {
        var text = string.IsNullOrWhiteSpace(detail) ? "The billing system refused the request." : detail!;
        return status switch
        {
            404 => new BillingException(404, $"Not found in the billing system. {text}".Trim()),
            401 or 403 => new BillingException(502, "The billing system is not available (credentials rejected)."),
            429 => new BillingException(503, "The billing system is busy; try again shortly."),
            >= 500 => new BillingException(503, "The billing system is unavailable; try again shortly."),
            _ => new BillingException(422, text),
        };
    }

    /// <summary>Case A operation: typed error body.</summary>
    private async Task<T> Call<T, TError>(Func<Task<T>> call, Func<TError, string> describe) where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            string detail;
            try { detail = describe(ex.Error); } catch (Exception) { detail = string.Empty; }
            if (string.IsNullOrEmpty(detail) && ex.Error.TryGetRawError(out var raw))
                detail = Truncate(raw.ReadAsString());
            _logger.LogWarning("Maxio refused {Method} {Status}: {Detail}", ex.Method, (int)ex.StatusCode, detail);
            throw Refused((int)ex.StatusCode, detail);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>Case B operation: raw error body.</summary>
    private async Task<T> CallRaw<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            var detail = Truncate(ex.Error.ReadAsString());
            _logger.LogWarning("Maxio refused {Method} {Status}: {Detail}", ex.Method, (int)ex.StatusCode, detail);
            throw Refused((int)ex.StatusCode, (int)ex.StatusCode == 404 ? null : detail);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex);
        }
    }

    private static string Truncate(string? s) => s == null ? string.Empty : s.Length > 300 ? s[..300] : s;

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException bad when (int)bad.StatusCode >= 400:
                // an error answer whose body did not fit: the status still tells what happened
                return Refused((int)bad.StatusCode, null);
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio returned an unreadable body ({Status})", (int)rde.StatusCode);
                return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            case ApiException api:
                _logger.LogWarning("Maxio error {Status}", (int)api.StatusCode);
                return Refused((int)api.StatusCode, null);
            case SdkTimeoutException:
                return new BillingException(503, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                return new BillingException(503, "The billing system is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or were rejected");
                return new BillingException(502, "The billing system is not available (credentials).", ex);
            case OperationCanceledException:
                return new BillingException(503, "The request was cancelled before it finished.", ex);
            default:
                throw ex;
        }
    }

    // ---------------------------------------------------------------- plans

    private static PlanDto ToPlan(Product p, CatalogBrand? brand, string? currency) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
        Currency = currency,
        BrandId = brand?.Id ?? 0,
        BrandName = brand?.Brand,
    };

    private async Task<string?> SiteCurrency(CancellationToken ct)
    {
        var site = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct));
        return site.Site.Currency;
    }

    /// <summary>The plans the shop offers: every non-archived product of a catalog brand's product family.</summary>
    public async Task<PlanListDto> ListPlansAsync(bool forStaff, CancellationToken ct)
    {
        var result = new PlanListDto();
        var brands = await _brands.ListAsync(ct);
        var currency = await SiteCurrency(ct);
        foreach (var brand in brands)
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { result.Truncated = true; break; }
                IReadOnlyList<ProductResponse> products;
                try
                {
                    products = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                        new Req.ProductFamilies.ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = "handle:" + BrandHandle(brand.Id),
                            Page = page,
                            PerPage = PageSize,
                        }, cancellationToken: ct),
                        (MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError e) => string.Empty);
                }
                catch (BillingException ex) when (ex.StatusCode == 404)
                {
                    break; // no family for this brand yet: no plans
                }
                if (products.Count == 0) break;
                foreach (var pr in products)
                {
                    var p = pr.Product;
                    if (p.ArchivedAt != null) continue;
                    if (!forStaff && p.RequireCreditCard == true) continue;
                    result.Plans.Add(ToPlan(p, brand, currency));
                }
                if (products.Count < PageSize) break;
            }
        }
        return result;
    }

    public async Task<PlanDto> RequirePlanByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var plans = await ListPlansAsync(false, ct);
        return plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw new BillingException(404, $"No plan with handle '{handle}' is on offer.");
    }

    // ---------------------------------------------------------------- customers

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var c = await CallRaw(() => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return c.Customer.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<int> EnsureCustomerAsync(string shopper, CancellationToken ct)
    {
        var id = await FindCustomerId(shopper, ct);
        if (id != null) return id.Value;

        var user = await _users.FindByNameAsync(shopper);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(400, "The account has no email address, so it cannot be set up for billing.");

        var created = await _claims.RunAsync($"customer:{shopper}",
            async (claimId, token) =>
            {
                try
                {
                    var c = await Call(() => _client.Customers.CreateCustomer(
                        new Req.Customers.CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = email.Split('@')[0],
                                    LastName = "Shopper",
                                    Email = email,
                                    Reference = shopper,
                                }
                            }
                        }, cancellationToken: token),
                        (MaxioAdvancedBilling.Errors.CreateCustomerError e) =>
                            e.TryGetCustomerErrorResponse1(out var b) ? Truncate(System.Text.Json.JsonSerializer.Serialize(b.Errors)) : string.Empty);
                    return new CustomerRef { Id = c.Customer.Id ?? 0 };
                }
                catch (BillingException ex) when (ex.StatusCode == 422)
                {
                    // the provider holds the customer already (earlier attempt / other instance): re-read it
                    var existing = await FindCustomerId(shopper, token);
                    if (existing != null) return new CustomerRef { Id = existing.Value };
                    throw;
                }
            },
            async (claimId, token) =>
            {
                var existing = await FindCustomerId(shopper, token);
                return existing == null ? null : new CustomerRef { Id = existing.Value };
            });
        return created.Id;
    }

    public class CustomerRef
    {
        public int Id { get; set; }
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<Subscription> ReadRawSubscription(int id, CancellationToken ct)
    {
        var s = await CallRaw(() => _client.Subscriptions.ReadSubscription(
            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return s.Subscription;
    }

    /// <summary>The subscription, only if it belongs to the shopper; otherwise 404 (existence is not revealed).</summary>
    public async Task<Subscription> LoadOwnedAsync(int id, string shopper, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadRawSubscription(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "No such subscription."); }
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.Ordinal))
            throw new BillingException(404, "No such subscription.");
        return sub;
    }

    private static bool Is(Subscription s, SubscriptionState state) => s.State != null && s.State == state;

    private async Task<(bool Paid, bool Complete)> ComputePaid(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents == null)
            throw new BillingException(502, "The billing system did not report the subscription balance.");
        if (s.BalanceInCents > 0) return (false, true);
        for (var page = 1; page <= 10; page++)
        {
            var list = await CallRaw(() => _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PageSize,
            }, cancellationToken: ct));
            foreach (var inv in list.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return (false, true);
            }
            if (list.Invoices.Count < PageSize) return (true, true);
        }
        return (false, false); // cannot prove nothing is owed
    }

    public async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
    {
        var (paid, complete) = await ComputePaid(s, ct);
        return new SubscriptionDto
        {
            Id = s.Id ?? 0,
            State = s.State?.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = paid,
            PaidCheckComplete = complete,
            BalanceInCents = s.BalanceInCents,
            NextBillingAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
        };
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(int id, string shopper, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, shopper, ct);
        return await ToDtoAsync(sub, ct);
    }

    public async Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlanByHandleAsync(planHandle, ct);
        var customerId = await EnsureCustomerAsync(shopper, ct);

        return await _claims.RunAsync($"subscribe:{shopper}:{plan.Handle}",
            async (claimId, token) =>
            {
                var site = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: token));
                // no card details: the shopper is invoiced / remits payment instead of being charged a card
                CollectionMethod method = site.Site.RelationshipInvoicingEnabled switch
                {
                    true => CollectionMethod.Remittance,
                    false => CollectionMethod.Invoice,
                    _ => throw new BillingException(502, "The billing system did not report its invoicing mode."),
                };
                var created = await Call(() => _client.Subscriptions.CreateSubscription(
                    new Req.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = SubscriptionReference(claimId),
                            }
                        }
                    }, cancellationToken: token),
                    (MaxioAdvancedBilling.Errors.CreateSubscriptionError e) =>
                        FromList(e.TryGetErrorListResponse1(out var l) ? l : null));
                return await ToDtoAsync(created.Subscription, token);
            },
            async (claimId, token) =>
            {
                try
                {
                    var found = await _client.Subscriptions.FindSubscription(
                        new Req.Subscriptions.FindSubscriptionRequest { Reference = SubscriptionReference(claimId) },
                        cancellationToken: token);
                    return await ToDtoAsync(found.Subscription, token);
                }
                catch (ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError> ex)
                    when (ex.Error.TryGetNoContent(out _))
                {
                    return null; // not created
                }
                catch (Exception ex) when (ex is not BillingException) { throw Translate(ex); }
            });
    }

    private static string SubscriptionReference(Guid claimId) => "eshop-" + claimId.ToString("N");

    private static BillingException Conflict(string message) => new(409, message);

    public async Task<SubscriptionDto> PauseAsync(int id, string shopper, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, shopper, ct);
        if (!(Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)))
            throw Conflict($"A subscription in state '{sub.State?.Value}' cannot be paused.");
        return await _claims.RunAsync($"pause:{id}",
            async (_, token) =>
            {
                var r = await Call(() => _client.SubscriptionStatus.PauseSubscription(
                    new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                    (MaxioAdvancedBilling.Errors.PauseSubscriptionError e) => FromList(e.TryGetErrorListResponse1(out var l) ? l : null));
                return await ToDtoAsync(r.Subscription, token);
            },
            (_, token) => SettleIf(id, s => Is(s, SubscriptionState.OnHold), token));
    }

    public async Task<SubscriptionDto> ResumeAsync(int id, string shopper, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, shopper, ct);
        if (!Is(sub, SubscriptionState.OnHold))
            throw Conflict($"A subscription in state '{sub.State?.Value}' is not paused.");
        return await _claims.RunAsync($"resume:{id}",
            async (_, token) =>
            {
                var r = await Call(() => _client.SubscriptionStatus.ResumeSubscription(
                    new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                    (MaxioAdvancedBilling.Errors.ResumeSubscriptionError e) => FromList(e.TryGetErrorListResponse1(out var l) ? l : null));
                return await ToDtoAsync(r.Subscription, token);
            },
            (_, token) => SettleIf(id, s => !Is(s, SubscriptionState.OnHold), token));
    }

    public async Task<SubscriptionDto> CancelAsync(int id, string shopper, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, shopper, ct);
        if (Is(sub, SubscriptionState.Canceled) || Is(sub, SubscriptionState.Expired) || Is(sub, SubscriptionState.FailedToCreate))
            throw Conflict($"A subscription in state '{sub.State?.Value}' cannot be cancelled.");
        return await _claims.RunAsync($"cancel:{id}",
            async (_, token) =>
            {
                var r = await Call(() => _client.SubscriptionStatus.CancelSubscription(
                    new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                    (MaxioAdvancedBilling.Errors.CancelSubscriptionError e) =>
                        e.TryGetCancelSubscriptionErrorResponse(out var b)
                            ? Truncate(System.Text.Json.JsonSerializer.Serialize(b)) : string.Empty);
                return await ToDtoAsync(r.Subscription, token);
            },
            (_, token) => SettleIf(id, s => Is(s, SubscriptionState.Canceled), token));
    }

    public async Task<SubscriptionDto> RestartAsync(int id, string shopper, CancellationToken ct)
    {
        var sub = await LoadOwnedAsync(id, shopper, ct);
        if (!Is(sub, SubscriptionState.Canceled))
            throw Conflict($"Only a cancelled subscription can be restarted; this one is '{sub.State?.Value}'.");
        return await _claims.RunAsync($"restart:{id}",
            async (_, token) =>
            {
                var r = await Call(() => _client.SubscriptionStatus.ReactivateSubscription(
                    new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true) },
                    }, cancellationToken: token),
                    (MaxioAdvancedBilling.Errors.ReactivateSubscriptionError e) => FromList(e.TryGetErrorListResponse1(out var l) ? l : null));
                return await ToDtoAsync(r.Subscription, token);
            },
            (_, token) => SettleIf(id, s => Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing), token));
    }

    public async Task<SubscriptionDto> SwitchAsync(int id, string shopper, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlanByHandleAsync(planHandle, ct);
        var sub = await LoadOwnedAsync(id, shopper, ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw Conflict("The subscription is already on that plan.");

        var active = Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing);
        return await _claims.RunAsync($"switch:{id}:{plan.Handle}",
            async (_, token) =>
            {
                Subscription changed;
                if (active)
                {
                    // keeps the billing period (and any staff-set next billing date)
                    var r = await Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                            }
                        }, cancellationToken: token),
                        (MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError e) => FromList(e.TryGetErrorListResponse1(out var l) ? l : null));
                    changed = r.Subscription;
                }
                else
                {
                    // migration is refused outside active/trialing (e.g. cancelled): change the product directly
                    var r = await Call(() => _client.Subscriptions.UpdateSubscription(
                        new Req.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: token),
                        (MaxioAdvancedBilling.Errors.UpdateSubscriptionError e) => FromList(e.TryGetErrorListResponse1(out var l) ? l : null));
                    changed = r.Subscription;
                }
                // confirm the subscription is on the new plan
                var now = await ReadRawSubscription(id, token);
                if (!string.Equals(now.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                    throw new BillingException(502, "The billing system did not put the subscription on the new plan.");
                return await ToDtoAsync(now, token);
            },
            (_, token) => SettleIf(id, s => string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal), token));
    }

    private async Task<SubscriptionDto?> SettleIf(int id, Func<Subscription, bool> done, CancellationToken token)
    {
        var s = await ReadRawSubscription(id, token);
        return done(s) ? await ToDtoAsync(s, token) : null;
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDto> UsageForDayAsync(int id, string shopper, DateOnly day, CancellationToken ct)
    {
        await LoadOwnedAsync(id, shopper, ct);
        var result = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        var components = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = components
            .Select(c => c.Component)
            .Where(c => c.Kind != null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null && c.ComponentId != null);

        // the since/until bounds are midnights: widen by a day each side, then keep exactly the picked day
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var comp in metered)
        {
            var cu = new ComponentUsageDto { ComponentId = comp.ComponentId!.Value, Name = comp.Name, UnitName = comp.UnitName };
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { result.Truncated = true; break; }
                var usages = await CallRaw(() => _client.SubscriptionComponents.ListUsages(
                    new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = comp.ComponentId.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize,
                    }, cancellationToken: ct));
                foreach (var u in usages)
                {
                    var usage = u.Usage;
                    if (usage.CreatedAt == null || DateOnly.FromDateTime(usage.CreatedAt.Value.DateTime) != day) continue;
                    var qty = QuantityOf(usage);
                    cu.Records.Add(new UsageRecordDto { Id = usage.Id, CreatedAt = usage.CreatedAt, Quantity = qty, Memo = usage.Memo });
                    cu.Total += qty;
                }
                if (usages.Count < PageSize) break;
            }
            result.Components.Add(cu);
        }
        return result;
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity == null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) &&
            decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var s = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return s.Length > 60 ? s[..60] : s;
    }

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, int? brandId, string? brandName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new BillingException(400, "The monthly price must be positive with at most two decimals.");
        if (brandId == null && string.IsNullOrWhiteSpace(brandName))
            throw new BillingException(400, "A brand is required.");

        var brands = await _brands.ListAsync(ct);
        var brand = brandId != null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, brandName!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
            throw new BillingException(400, "The brand is not one of the shop's catalog brands.");

        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");
        var handle = $"eshop-plan-{brand.Id}-{slug}";
        var currency = await SiteCurrency(ct);

        // the brand's product family (created once)
        await EnsureFamilyAsync(brand);

        return await _claims.RunAsync($"plan:{brand.Id}:{slug}",
            async (_, token) =>
            {
                try
                {
                    await CallRaw(() => _client.Products.ReadProductByHandle(
                        new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token));
                    throw new BillingException(409, $"A plan named '{name}' already exists for brand '{brand.Brand}'.");
                }
                catch (BillingException ex) when (ex.StatusCode == 404) { /* free: create it */ }

                var created = await Call(() => _client.Products.CreateProduct(
                    new Req.Products.CreateProductRequest
                    {
                        ProductFamilyId = "handle:" + BrandHandle(brand.Id),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name!.Trim(),
                                Description = name.Trim(),
                                Handle = handle,
                                PriceInCents = (long)(monthlyPrice * 100m),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            }
                        }
                    }, cancellationToken: token),
                    (MaxioAdvancedBilling.Errors.CreateProductError e) => FromList(e.TryGetErrorListResponse1(out var l) ? l : null));
                return ToPlan(created.Product, brand, currency);
            },
            async (_, token) =>
            {
                try
                {
                    var r = await CallRaw(() => _client.Products.ReadProductByHandle(
                        new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token));
                    return ToPlan(r.Product, brand, currency);
                }
                catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
            });
    }

    private async Task EnsureFamilyAsync(CatalogBrand brand)
    {
        var handle = BrandHandle(brand.Id);
        async Task<FamilyRef?> Find(CancellationToken token)
        {
            try
            {
                await Call(() => _client.ProductFamilies.ListProductsForProductFamily(
                    new Req.ProductFamilies.ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + handle, PerPage = 1 },
                    cancellationToken: token),
                    (MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError e) => string.Empty);
                return new FamilyRef();
            }
            catch (BillingException ex) when (ex.StatusCode == 404) { return null; }
        }

        using (var probe = new CancellationTokenSource(MaxioClaimStore.Budget))
        {
            if (await Find(probe.Token) != null) return;
        }

        await _claims.RunAsync($"family:{brand.Id}",
            async (_, token) =>
            {
                try
                {
                    await Call(() => _client.ProductFamilies.CreateProductFamily(
                        new Req.ProductFamilies.CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest
                            {
                                ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                            }
                        }, cancellationToken: token),
                        (MaxioAdvancedBilling.Errors.CreateProductFamilyError e) =>
                            FromList(e.TryGetErrorListResponse1(out var l) ? l : null));
                }
                catch (BillingException ex) when (ex.StatusCode == 422)
                {
                    // the handle is taken: the family already exists (earlier attempt / other instance)
                    if (await Find(token) == null) throw;
                }
                return new FamilyRef();
            },
            (_, token) => Find(token));
    }

    public class FamilyRef { }

    // ---------------------------------------------------------------- staff: currency price

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
        if (price <= 0) throw new BillingException(400, "The price must be positive.");
        var code = currency.Trim().ToUpperInvariant();

        var plans = await ListPlansAsync(true, ct);
        if (plans.Plans.All(p => p.Id != planId)) throw new BillingException(404, "No such plan.");

        var site = (await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var allowed = (site.NonPrimaryCurrencies ?? new List<string>()).Select(c => c.ToUpperInvariant()).ToList();
        if (!allowed.Contains(code))
            throw new BillingException(400, allowed.Count == 0
                ? "No additional currencies are enabled in the billing system."
                : $"Currency '{code}' is not enabled; enabled additional currencies: {string.Join(", ", allowed)}.");

        var product = (await CallRaw(() => _client.Products.ReadProduct(
            new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        if (product.DefaultProductPricePointId == null)
            throw new BillingException(409, "The plan has no default price point.");
        var pricePointId = product.DefaultProductPricePointId.Value;

        return await _claims.RunAsync($"currency:{planId}:{code}:{price.ToString(CultureInfo.InvariantCulture)}",
            async (_, token) =>
            {
                var pp = (await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(
                    new Req.ProductPricePoints.ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true,
                    }, cancellationToken: token))).PricePoint;
                if (pp.Type != null && pp.Type == PricePointType.Custom)
                    throw new BillingException(409, "Currency prices cannot be set on a custom price point.");

                var existing = pp.CurrencyPrices?.FirstOrDefault(c =>
                    string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                CurrencyPrice? saved;
                if (existing?.Id != null)
                {
                    var r = await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price } }
                            }
                        }, cancellationToken: token),
                        (MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError e) =>
                            e.TryGetErrorArrayMapResponse1(out var b) ? Truncate(System.Text.Json.JsonSerializer.Serialize(b.Errors)) : string.Empty);
                    saved = r.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    var r = await Call(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice { Currency = code, Price = (int)price, Role = CurrencyPriceRole.Baseline }
                                }
                            }
                        }, cancellationToken: token),
                        (MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError e) =>
                            e.TryGetErrorArrayMapResponse1(out var b) ? Truncate(System.Text.Json.JsonSerializer.Serialize(b.Errors)) : string.Empty);
                    saved = r.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                    if (saved != null && saved.Price != (double)price && saved.Id != null)
                    {
                        // create takes whole units only: set the exact amount
                        var u = await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                            new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new UpdateCurrencyPricesRequest
                                {
                                    CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = saved.Id.Value, Price = (double)price } }
                                }
                            }, cancellationToken: token),
                            (MaxioAdvancedBilling.Errors.UpdateProductCurrencyPricesError e) =>
                                e.TryGetErrorArrayMapResponse1(out var b) ? Truncate(System.Text.Json.JsonSerializer.Serialize(b.Errors)) : string.Empty);
                        saved = u.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) ?? saved;
                    }
                }
                return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = saved?.Price, FormattedPrice = saved?.FormattedPrice };
            },
            async (_, token) =>
            {
                var pp = (await CallRaw(() => _client.ProductPricePoints.ReadProductPricePoint(
                    new Req.ProductPricePoints.ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true,
                    }, cancellationToken: token))).PricePoint;
                var c = pp.CurrencyPrices?.FirstOrDefault(x => string.Equals(x.Currency, code, StringComparison.OrdinalIgnoreCase));
                return c != null && c.Price == (double)price
                    ? new CurrencyPriceDto { PlanId = planId, Currency = code, Price = c.Price, FormattedPrice = c.FormattedPrice }
                    : null;
            });
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct)
    {
        Subscription sub;
        try { sub = await ReadRawSubscription(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "No such subscription."); }

        if (!(Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)))
            throw Conflict($"A subscription in state '{sub.State?.Value}' is not billed, so it has no next billing date.");
        if (sub.CurrentPeriodEndsAt == null)
            throw new BillingException(502, "The billing system did not report the subscription's billing period.");

        // noon on that calendar day in the site's own time zone (offset taken from the subscription's timestamps)
        var offset = sub.CurrentPeriodEndsAt.Value.Offset;
        var when = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        if (when <= DateTimeOffset.UtcNow)
            throw new BillingException(400, "The next billing date must be in the future.");

        bool Landed(Subscription s) => s.CurrentPeriodEndsAt != null &&
            DateOnly.FromDateTime(s.CurrentPeriodEndsAt.Value.DateTime) == date;

        return await _claims.RunAsync($"nextbilling:{id}:{date:yyyy-MM-dd}",
            async (_, token) =>
            {
                await Call(() => _client.Subscriptions.UpdateSubscription(
                    new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription { NextBillingAt = when }
                        }
                    }, cancellationToken: token),
                    (MaxioAdvancedBilling.Errors.UpdateSubscriptionError e) => FromList(e.TryGetErrorListResponse1(out var l) ? l : null));
                // the response carries no next_billing_at: confirm from the stored billing period
                var now = await ReadRawSubscription(id, token);
                if (!Landed(now))
                    throw new BillingException(502, $"The billing system did not apply the date; it now bills on {now.CurrentPeriodEndsAt:yyyy-MM-dd}.");
                return await ToDtoAsync(now, token);
            },
            (_, token) => SettleIf(id, Landed, token));
    }
}
