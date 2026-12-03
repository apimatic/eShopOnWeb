using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MxProduct = MaxioAdvancedBilling.Models.Product;
using MxSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The only place the app talks to Maxio. Every call is bounded by one total budget, every failure is turned into
/// a <see cref="BillingException"/> (4xx with Maxio's reason where the request cannot be carried out).
/// </summary>
public class MaxioBillingService
{
    public const string PlanFamilyHandle = "eshoponweb-plans";
    private const int PageSize = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SubscribeRepeatWindow = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ClaimStore _claims;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;
    private CancellationToken _ct;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db, ClaimStore claims,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _claims = claims;
        _users = users;
        _logger = logger;
    }

    /// <summary>Runs one operation under a single total time budget linked to the request's own cancellation.</summary>
    public async Task<T> RunAsync<T>(CancellationToken requestAborted, Func<Task<T>> operation)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        _ct = cts.Token;
        try
        {
            return await operation();
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    // ---------------------------------------------------------------- Maxio call wrapper / error mapping

    private static string? ListReason<TErr>(ApiException ex, TryErrorList<TErr> read) where TErr : ApiError
    {
        if (ex is ApiException<TErr> typed && read(typed.Error, out var list) && list is not null)
            return string.Join("; ", list.Errors);
        return null;
    }

    private delegate bool TryErrorList<TErr>(TErr error, out ErrorListResponse1? list);

    private static string? RawReason(ApiException ex)
    {
        if (ex is ApiException<RawError> raw)
        {
            var text = raw.Error.ReadAsString();
            return string.IsNullOrWhiteSpace(text) ? null : (text.Length > 500 ? text[..500] : text);
        }
        return null;
    }

    private static BillingException Translate(ApiException ex, Func<ApiException, string?>? describe, int refusalStatus)
    {
        var status = (int)ex.StatusCode;
        var reason = describe?.Invoke(ex) ?? RawReason(ex);
        if (ex is ResponseDeserializationException)
            return new BillingException(502, status is >= 200 and < 300
                ? "The billing system answered, but the answer could not be read."
                : "The billing system refused the request.", ex);
        return status switch
        {
            404 => new BillingException(404, reason is null ? "Not found in the billing system." : $"Not found in the billing system: {reason}", ex),
            401 or 403 => new BillingException(502, "The billing system is unavailable.", ex),
            429 => new BillingException(503, "The billing system is busy; try again shortly.", ex),
            >= 400 and < 500 => new BillingException(refusalStatus, reason is null ? "The billing system refused the request." : $"The billing system refused the request: {reason}", ex),
            _ => new BillingException(502, "The billing system failed to process the request.", ex),
        };
    }

    /// <param name="settle">For a write: re-reads Maxio after a connection failure. Returns null when the write did not land.</param>
    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, Func<ApiException, string?>? describe = null,
        int refusalStatus = 422, Func<CancellationToken, Task<T?>>? settle = null) where T : class
    {
        try
        {
            return await call(_ct);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio refused a call: {Method} {Status}", ex.Method, (int)ex.StatusCode);
            throw Translate(ex, describe, refusalStatus);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio call failed without a usable answer");
            if (settle is not null)
            {
                using var settleCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    var found = await settle(settleCts.Token);
                    if (found is not null) return found;
                }
                catch (Exception settleEx) when (settleEx is SdkException or OperationCanceledException)
                {
                    _logger.LogError(settleEx, "Could not settle an unknown outcome");
                }
                throw new BillingException(502, "The billing system did not confirm the change; its outcome is unknown. Check the subscription before retrying.", ex);
            }
            throw new BillingException(ex is SdkTimeoutException ? 504 : 502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials were not accepted");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    // ---------------------------------------------------------------- plans (features 1, 8, 9)

    private async Task<(List<MxProduct> Products, bool Truncated)> ListAllProductsAsync()
    {
        var all = new List<MxProduct>();
        const int maxPages = 50;
        for (var page = 1; page <= maxPages; page++)
        {
            var current = page;
            var items = await Call(ct => _client.Products.ListProducts(new ListProductsRequest { Page = current, PerPage = PageSize }, cancellationToken: ct));
            all.AddRange(items.Select(i => i.Product));
            if (items.Count < PageSize) return (all, false);
        }
        return (all, true);
    }

    private async Task<PlanDto> ToPlanAsync(MxProduct p)
    {
        var map = await _db.PlanBrands.AsNoTracking().FirstOrDefaultAsync(b => b.MaxioProductId == p.Id, _ct);
        string? brand = null;
        if (map is not null)
            brand = (await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == map.CatalogBrandId, _ct))?.Brand;
        return new PlanDto
        {
            Id = p.Id ?? 0,
            Handle = p.Handle ?? string.Empty,
            Name = p.Name ?? string.Empty,
            Description = p.Description,
            PriceInCents = p.PriceInCents ?? 0,
            Price = (p.PriceInCents ?? 0) / 100m,
            Interval = p.Interval is null ? null : $"{p.Interval} {p.IntervalUnit}",
            BrandId = map?.CatalogBrandId,
            Brand = brand,
        };
    }

    public async Task<PlanListDto> ListPlansAsync()
    {
        var (products, truncated) = await ListAllProductsAsync();
        var dto = new PlanListDto { Truncated = truncated };
        foreach (var p in products.Where(p => p.ArchivedAt is null))
            dto.Plans.Add(await ToPlanAsync(p));
        return dto;
    }

    /// <summary>The cross-operation invariant: a plan this app accepts is one the plan listing offers.</summary>
    private async Task<MxProduct> RequireListablePlanByHandleAsync(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await ListAllProductsAsync();
        var found = products.FirstOrDefault(p => p.ArchivedAt is null && string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            if (truncated) throw new BillingException(503, "The plan list is too large to check right now; try again shortly.");
            throw new BillingException(404, $"No plan with handle '{handle}' is available to subscribe to.");
        }
        return found;
    }

    public async Task<ClaimOutcome<PlanDto>> CreatePlanAsync(string? name, decimal? price, int? brandId)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (decimal.Round(price.Value, 2) != price.Value) throw new BillingException(400, "price can have at most two decimals.");
        if (brandId is null) throw new BillingException(400, "brandId is required.");
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == brandId, _ct);
        if (brand is null) throw new BillingException(400, $"brandId {brandId} is not one of the catalog brands.");
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var cents = (long)decimal.Round(price.Value * 100m, 0);

        return await _claims.RunAsync($"plan:{handle}:{cents}:{brandId}", async () =>
        {
            var familyId = await EnsurePlanFamilyAsync();
            var description = $"{name.Trim()} ({brand.Brand})";
            var created = await CreateProductCore(familyId, name.Trim(), description, cents, handle);
            _db.PlanBrands.Add(new PlanBrand { MaxioProductId = created.Id ?? 0, Handle = handle, CatalogBrandId = brand.Id });
            await _db.SaveChangesAsync(_ct);
            return new ClaimOutcome<PlanDto>(201, await ToPlanAsync(created));
        }, null, _ct);
    }

    private async Task<MxProduct> CreateProductCore(int familyId, string name, string description, long cents, string handle)
    {
        try
        {
            var resp = await Call(ct => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Description = description,
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                    },
                },
            }, cancellationToken: ct),
            ex => ListReason<CreateProductError>(ex, (CreateProductError e, out ErrorListResponse1? l) => e.TryGetErrorListResponse1(out l)),
            settle: async ct =>
            {
                try
                {
                    var r = await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct);
                    return r.Product.PriceInCents == cents ? r : null;
                }
                catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
            });
            return resp.Product;
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            // refused: maybe that handle exists now. Carry on only when it is the same plan.
            var existing = await TryReadProductByHandle(handle);
            if (existing is null) throw;
            if (existing.PriceInCents == cents && existing.ArchivedAt is null) return existing;
            throw new BillingException(409, $"A plan with handle '{handle}' already exists with a different price.", ex);
        }
    }

    private async Task<MxProduct?> TryReadProductByHandle(string handle)
    {
        try
        {
            var r = await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: _ct);
            return r.Product;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
        catch (SdkException ex) { throw new BillingException(502, "The billing system is unavailable.", ex); }
    }

    private async Task<int> EnsurePlanFamilyAsync()
    {
        var outcome = await _claims.RunAsync($"family:{PlanFamilyHandle}", async () =>
        {
            var existing = await FindFamilyAsync();
            if (existing is not null) return new ClaimOutcome<int>(200, existing.Value);
            try
            {
                var created = await Call(ct => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = "eShopOnWeb plans", Handle = PlanFamilyHandle },
                    },
                }, cancellationToken: ct),
                ex => ListReason<CreateProductFamilyError>(ex, (CreateProductFamilyError e, out ErrorListResponse1? l) => e.TryGetErrorListResponse1(out l)));
                return new ClaimOutcome<int>(200, created.ProductFamily.Id ?? throw new BillingException(502, "The billing system returned no family id."));
            }
            catch (BillingException ex) when (ex.StatusCode == 422)
            {
                var winner = await FindFamilyAsync();
                if (winner is null) throw;
                return new ClaimOutcome<int>(200, winner.Value);
            }
        }, null, _ct);
        return outcome.Value;
    }

    private async Task<int?> FindFamilyAsync()
    {
        var families = await Call(ct => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && string.Equals(f.Handle, PlanFamilyHandle, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    public async Task<ClaimOutcome<CurrencyPriceDto>> AddCurrencyPriceAsync(int planId, string? currency, decimal? price)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (price.Value != decimal.Truncate(price.Value))
            throw new BillingException(400, "price must be a whole number of currency units.");
        var code = currency.Trim().ToUpperInvariant();

        var (products, truncated) = await ListAllProductsAsync();
        var plan = products.FirstOrDefault(p => p.ArchivedAt is null && p.Id == planId);
        if (plan is null)
            throw truncated ? new BillingException(503, "The plan list is too large to check right now; try again shortly.")
                            : new BillingException(404, $"Plan {planId} was not found.");

        var site = (await Call(ct => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, allowed.Count == 0
                ? "The billing site has no additional currencies enabled."
                : $"Currency '{code}' is not enabled on the billing site. Enabled: {string.Join(", ", allowed)}.");

        var pricePointId = (await Call(ct => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct)))
            .Product.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point to price in another currency.");

        return await _claims.RunAsync($"currency:{planId}:{code}:{price.Value.ToString(CultureInfo.InvariantCulture)}", async () =>
        {
            var resp = await Call(ct => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new List<CreateProductCurrencyPrice>
                    {
                        new() { Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline },
                    },
                },
            }, cancellationToken: ct),
            ex => ex is ApiException<CreateProductCurrencyPricesError> t && t.Error.TryGetErrorArrayMapResponse1(out var m)
                ? System.Text.Json.JsonSerializer.Serialize(m.Errors) : null, 409);
            var echoed = resp.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (echoed is null)
                throw new BillingException(502, "The billing system did not confirm the currency price.");
            return new ClaimOutcome<CurrencyPriceDto>(201, new CurrencyPriceDto
            {
                PlanId = planId,
                Currency = code,
                Price = (decimal)(echoed.Price ?? (double)price.Value),
            });
        }, null, _ct);
    }

    // ---------------------------------------------------------------- customer link / ownership

    private async Task<int> EnsureCustomerAsync(string userName)
    {
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            var link = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, _ct);
            if (link?.MaxioCustomerId is int known) return known;
            if (link is not null)
            {
                // another request is creating this user's customer: wait for it
                await Task.Delay(200, _ct);
                continue;
            }

            _db.MaxioCustomerLinks.Add(new MaxioCustomerLink { UserName = userName });
            try { await _db.SaveChangesAsync(_ct); }
            catch (Exception ex) when (ClaimStore.IsDuplicateKey(ex)) { _db.ChangeTracker.Clear(); continue; }

            try
            {
                var id = await FindOrCreateCustomerAsync(userName);
                _db.ChangeTracker.Clear();
                var row = await _db.MaxioCustomerLinks.FirstAsync(l => l.UserName == userName, _ct);
                row.MaxioCustomerId = id;
                await _db.SaveChangesAsync(_ct);
                return id;
            }
            catch
            {
                _db.ChangeTracker.Clear();
                var row = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserName == userName && l.MaxioCustomerId == null);
                if (row is not null) { _db.MaxioCustomerLinks.Remove(row); await _db.SaveChangesAsync(); }
                throw;
            }
        }
    }

    private async Task<int?> TryReadCustomerByReference(string reference)
    {
        try
        {
            var r = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: _ct);
            return r.Customer.Id;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
        catch (SdkException ex) when (ex is not ApiException) { throw new BillingException(502, "The billing system is unreachable.", ex); }
        catch (ApiException ex) { throw Translate(ex, null, 422); }
    }

    private async Task<int> FindOrCreateCustomerAsync(string userName)
    {
        var existing = await TryReadCustomerByReference(userName);
        if (existing is not null) return existing.Value;

        var user = await _users.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : (userName.Contains('@') ? userName : $"{Slug(userName)}@example.com");
        var first = email.Split('@')[0];
        try
        {
            var created = await Call(ct => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first.Length == 0 ? "Shopper" : first, LastName = "Shopper", Email = email, Reference = userName },
                },
            }, cancellationToken: ct),
            ex => ex is ApiException<CreateCustomerError> t && t.Error.TryGetCustomerErrorResponse1(out var c) ? c.ToString() : null,
            settle: async ct => await TryReadCustomerByReferenceFull(userName, ct));
            return created.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            // the create lost a race (or the reference exists): what we asked for exists now
            var winner = await TryReadCustomerByReference(userName);
            if (winner is null) throw;
            return winner.Value;
        }
    }

    private async Task<CustomerResponse?> TryReadCustomerByReferenceFull(string reference, CancellationToken ct)
    {
        try { return await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct); }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
    }

    private async Task<int?> LinkedCustomerIdAsync(string userName) =>
        (await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == userName, _ct))?.MaxioCustomerId;

    private static BillingException NotYours(int id) => new(404, $"Subscription {id} was not found.");

    private async Task<MxSubscription> ReadSubscriptionRawAsync(int id)
    {
        var resp = await Call(ct => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return resp.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    /// <summary>Reads a subscription and proves it belongs to the caller; anything else is a 404.</summary>
    private async Task<MxSubscription> ReadOwnedAsync(string userName, int id)
    {
        var customerId = await LinkedCustomerIdAsync(userName);
        if (customerId is null) throw NotYours(id);
        MxSubscription sub;
        try { sub = await ReadSubscriptionRawAsync(id); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw NotYours(id); }
        if (sub.Customer?.Id != customerId) throw NotYours(id);
        return sub;
    }

    // ---------------------------------------------------------------- subscription view + paid (feature 3)

    private static decimal ParseMoney(string? s) =>
        decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    private async Task<bool> IsPaidAsync(MxSubscription sub)
    {
        if ((sub.BalanceInCents ?? 0) > 0) return false;
        var state = sub.State;
        if (state is not null && (state == SubscriptionState.PastDue || state == SubscriptionState.Unpaid || state == SubscriptionState.SoftFailure))
            return false;

        const int maxPages = 20;
        for (var page = 1; page <= maxPages; page++)
        {
            var current = page;
            ListInvoicesResponse resp;
            try
            {
                resp = await Call(ct => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Page = current,
                    PerPage = PageSize,
                }, cancellationToken: ct));
            }
            catch (BillingException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                // invoices are not readable on this site: the balance and state above are all there is
                return true;
            }
            var invoices = resp.Invoices;
            foreach (var inv in invoices)
            {
                var s = inv.Status;
                var open = s is not null && (s == InvoiceStatus.Open || s == InvoiceStatus.Processing);
                if (open && ParseMoney(inv.DueAmount) > 0) return false;
            }
            if (invoices.Count < PageSize) return true;
        }
        throw new BillingException(502, "The payment state of this subscription could not be determined.");
    }

    private async Task<SubscriptionDto> ToDtoAsync(MxSubscription sub) => new()
    {
        Id = sub.Id ?? 0,
        State = sub.State?.Value ?? string.Empty,
        PlanHandle = sub.Product?.Handle,
        PlanName = sub.Product?.Name,
        PlanId = sub.Product?.Id,
        Paid = await IsPaidAsync(sub),
        NextBillingAt = sub.NextAssessmentAt,
    };

    public async Task<SubscriptionDto> GetSubscriptionAsync(string user, int id) =>
        await ToDtoAsync(await ReadOwnedAsync(user, id));

    // ---------------------------------------------------------------- subscribe (feature 2)

    private async Task<CollectionMethod> NoCardMethodAsync()
    {
        var site = (await Call(ct => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        return site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    public async Task<ClaimOutcome<SubscriptionDto>> SubscribeAsync(string user, string? planHandle)
    {
        var plan = await RequireListablePlanByHandleAsync(planHandle);
        var handle = plan.Handle!;
        return await _claims.RunAsync($"subscribe:{user}:{handle}", async () =>
        {
            var customerId = await EnsureCustomerAsync(user);
            var method = await NoCardMethodAsync();
            var reference = $"eshop-{Guid.NewGuid():N}";
            var resp = await Call(ct => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = method,
                        Reference = reference,
                    },
                },
            }, cancellationToken: ct),
            ex => ListReason<CreateSubscriptionError>(ex, (CreateSubscriptionError e, out ErrorListResponse1? l) => e.TryGetErrorListResponse1(out l)),
            settle: async ct =>
            {
                try { return await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct); }
                catch (ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
            });
            var fresh = await ReadSubscriptionRawAsync(resp.Subscription.Id ?? throw new BillingException(502, "The billing system returned no subscription id."));
            return new ClaimOutcome<SubscriptionDto>(201, await ToDtoAsync(fresh));
        }, SubscribeRepeatWindow, _ct);
    }

    // ---------------------------------------------------------------- state changes (features 4, 5, 6, 10)

    private string ActionKey(string action, MxSubscription sub, string extra = "") =>
        $"{action}:{sub.Id}:{extra}{sub.State?.Value}:{sub.UpdatedAt?.UtcTicks}";

    private async Task<ClaimOutcome<SubscriptionDto>> ChangeStateAsync(string user, int id, string action,
        Func<MxSubscription, string?> refusal, Func<MxSubscription, Task> perform, Func<MxSubscription, bool> applied)
    {
        var sub = await ReadOwnedAsync(user, id);
        var why = refusal(sub);
        if (why is not null) throw new BillingException(409, why);
        return await _claims.RunAsync(ActionKey(action, sub), async () =>
        {
            await perform(sub);
            var fresh = await ReadSubscriptionRawAsync(id);
            if (!applied(fresh)) throw new BillingException(502, $"The billing system did not apply the {action}.");
            return new ClaimOutcome<SubscriptionDto>(200, await ToDtoAsync(fresh));
        }, null, _ct);
    }

    private static bool Is(MxSubscription s, SubscriptionState state) => s.State is not null && s.State == state;

    public Task<ClaimOutcome<SubscriptionDto>> PauseAsync(string user, int id) => ChangeStateAsync(user, id, "pause",
        s => Is(s, SubscriptionState.OnHold) ? "The subscription is already paused."
            : Is(s, SubscriptionState.Canceled) ? "A cancelled subscription cannot be paused; restart it first."
            : Is(s, SubscriptionState.Expired) ? "An expired subscription cannot be paused." : null,
        async s => await Call(ct => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() }, cancellationToken: ct),
            ex => ListReason<PauseSubscriptionError>(ex, (PauseSubscriptionError e, out ErrorListResponse1? l) => e.TryGetErrorListResponse1(out l)), 409,
            settle: async ct =>
            {
                var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return Is(r.Subscription, SubscriptionState.OnHold) ? new SubscriptionResponse { Subscription = r.Subscription } : null;
            }),
        f => Is(f, SubscriptionState.OnHold));

    public Task<ClaimOutcome<SubscriptionDto>> ResumeAsync(string user, int id) => ChangeStateAsync(user, id, "resume",
        s => Is(s, SubscriptionState.OnHold) ? null : "Only a paused subscription can be resumed.",
        async s => await Call(ct => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            ex => ListReason<ResumeSubscriptionError>(ex, (ResumeSubscriptionError e, out ErrorListResponse1? l) => e.TryGetErrorListResponse1(out l)), 409,
            settle: async ct =>
            {
                var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return Is(r.Subscription, SubscriptionState.OnHold) ? null : new SubscriptionResponse { Subscription = r.Subscription };
            }),
        f => !Is(f, SubscriptionState.OnHold));

    public Task<ClaimOutcome<SubscriptionDto>> CancelAsync(string user, int id) => ChangeStateAsync(user, id, "cancel",
        s => Is(s, SubscriptionState.Canceled) ? "The subscription is already cancelled." : null,
        async s => await Call(ct => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() },
            }, cancellationToken: ct),
            ex => ex is ApiException<CancelSubscriptionError> t && t.Error.TryGetCancelSubscriptionErrorResponse(out var c) ? c.ToString() : null, 409,
            settle: async ct =>
            {
                var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return Is(r.Subscription, SubscriptionState.Canceled) ? new SubscriptionResponse { Subscription = r.Subscription } : null;
            }),
        f => Is(f, SubscriptionState.Canceled));

    public Task<ClaimOutcome<SubscriptionDto>> RestartAsync(string user, int id) => ChangeStateAsync(user, id, "restart",
        s => Is(s, SubscriptionState.Canceled) ? null : "Only a cancelled subscription can be restarted.",
        async s => await Call(ct => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, cancellationToken: ct),
            ex => ListReason<ReactivateSubscriptionError>(ex, (ReactivateSubscriptionError e, out ErrorListResponse1? l) => e.TryGetErrorListResponse1(out l)), 409,
            settle: async ct =>
            {
                var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return Is(r.Subscription, SubscriptionState.Canceled) ? null : new SubscriptionResponse { Subscription = r.Subscription };
            }),
        f => !Is(f, SubscriptionState.Canceled));

    public async Task<ClaimOutcome<SubscriptionDto>> SwitchPlanAsync(string user, int id, string? planHandle)
    {
        var target = await RequireListablePlanByHandleAsync(planHandle);
        var handle = target.Handle!;
        var sub = await ReadOwnedAsync(user, id);
        if (string.Equals(sub.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");
        return await _claims.RunAsync(ActionKey("switch", sub, handle + ":"), async () =>
        {
            await Call(ct => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
            }, cancellationToken: ct),
            ex => ListReason<UpdateSubscriptionError>(ex, (UpdateSubscriptionError e, out ErrorListResponse1? l) => e.TryGetErrorListResponse1(out l)), 409,
            settle: async ct =>
            {
                var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return string.Equals(r.Subscription.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase) ? new SubscriptionResponse { Subscription = r.Subscription } : null;
            });
            var fresh = await ReadSubscriptionRawAsync(id);
            if (!string.Equals(fresh.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
            return new ClaimOutcome<SubscriptionDto>(200, await ToDtoAsync(fresh));
        }, null, _ct);
    }

    public async Task<ClaimOutcome<SubscriptionDto>> SetNextBillingDateAsync(int id, string? date)
    {
        if (string.IsNullOrWhiteSpace(date) || !DateTime.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date formatted YYYY-MM-DD.");
        MxSubscription sub;
        try { sub = await ReadSubscriptionRawAsync(id); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw NotYours(id); }

        var renewing = sub.State is not null && (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing
            || sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.SoftFailure);
        if (!renewing)
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed on a schedule, so it has no next billing date to set.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "This subscription bills on a calendar day (snap day); its billing date cannot be set directly.");

        var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;
        var todayLocal = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date <= todayLocal)
            throw new BillingException(400, "date must be after today.");
        var at = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, offset);

        return await _claims.RunAsync(ActionKey("nextbilling", sub, $"{date.Trim()}:"), async () =>
        {
            await Call(ct => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: ct),
            ex => ListReason<UpdateSubscriptionError>(ex, (UpdateSubscriptionError e, out ErrorListResponse1? l) => e.TryGetErrorListResponse1(out l)), 409,
            settle: async ct =>
            {
                var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return DateMatches(r.Subscription, day, offset) ? new SubscriptionResponse { Subscription = r.Subscription } : null;
            });
            var fresh = await ReadSubscriptionRawAsync(id);
            if (!DateMatches(fresh, day, offset))
                throw new BillingException(502, "The billing system did not apply the new billing date.");
            return new ClaimOutcome<SubscriptionDto>(200, await ToDtoAsync(fresh));
        }, null, _ct);
    }

    private static bool DateMatches(MxSubscription s, DateTime day, TimeSpan offset) =>
        (s.NextAssessmentAt is { } a && a.ToOffset(offset).Date == day.Date)
        || (s.CurrentPeriodEndsAt is { } e && e.ToOffset(offset).Date == day.Date);

    // ---------------------------------------------------------------- usage (feature 7)

    public async Task<UsageDto> GetUsageAsync(string user, int id, string? date)
    {
        if (string.IsNullOrWhiteSpace(date) || !DateTime.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date formatted YYYY-MM-DD.");
        await ReadOwnedAsync(user, id);

        var components = await Call(ct => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var dto = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var utcStart = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero);
        foreach (var c in components.Select(c => c.Component).Where(c => c is not null && c.Kind is not null && c.Kind == ComponentKind.MeteredComponent))
        {
            var cu = new ComponentUsageDto { ComponentId = c!.ComponentId ?? 0, ComponentHandle = c.ComponentHandle, Name = c.Name, UnitName = c.UnitName };
            const int maxPages = 25;
            var complete = false;
            for (var page = 1; page <= maxPages && !complete; page++)
            {
                var current = page;
                var usages = await Call(ct => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId ?? 0,
                    SinceDate = utcStart.AddDays(-1),
                    UntilDate = utcStart.AddDays(2),
                    Page = current,
                    PerPage = PageSize,
                }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is not { } at || at.Date != day.Date) continue; // the day, in the offset Maxio recorded it in
                    decimal? qty = null;
                    if (u.Quantity is { } q)
                    {
                        if (q.TryGetInt(out var qi)) qty = qi;
                        else if (q.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out var qd)) qty = qd;
                    }
                    cu.Entries.Add(new UsageEntryDto { Id = u.Id, Quantity = qty, Memo = u.Memo, RecordedAt = at });
                    cu.TotalQuantity += qty ?? 0;
                }
                if (usages.Count < PageSize) complete = true;
            }
            cu.Truncated = !complete;
            dto.Truncated |= cu.Truncated;
            dto.Components.Add(cu);
        }
        return dto;
    }

    // ---------------------------------------------------------------- helpers

    public static string Slug(string value)
    {
        var sb = new StringBuilder();
        var lastDash = true;
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') { sb.Append(ch); lastDash = false; }
            else if (!lastDash) { sb.Append('-'); lastDash = true; }
        }
        return sb.ToString().Trim('-');
    }
}
