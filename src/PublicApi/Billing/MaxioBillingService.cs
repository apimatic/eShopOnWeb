using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the subscription-billing feature. Failures surface as <see cref="BillingException"/>
/// carrying a 4xx/5xx status and a caller-safe reason.
/// </summary>
public class MaxioBillingService
{
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 50;

    // Writes that must not run twice at once (double submit): claimed before the SDK call, released afterwards.
    private static readonly ConcurrentDictionary<string, byte> _claims = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IRepository<CatalogBrand> _brandRepository;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, UserManager<ApplicationUser> userManager,
        IRepository<CatalogBrand> brandRepository, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _userManager = userManager;
        _brandRepository = brandRepository;
        _logger = logger;
    }

    // ------------------------------------------------------------------ error boundary

    private static string Reasons(ErrorListResponse1? list) =>
        list is { Errors.Count: > 0 } ? string.Join("; ", list.Errors) : string.Empty;

    private static BillingException Translate(int status, string? reason, string action)
    {
        var detail = string.IsNullOrWhiteSpace(reason) ? "" : $": {reason}";
        return status switch
        {
            404 => new BillingException(404, $"{action}: not found in the billing system{detail}"),
            400 => new BillingException(400, $"{action}: rejected by the billing system{detail}"),
            409 or 422 => new BillingException(409, $"{action}: the billing system refused the request{detail}"),
            429 => new BillingException(503, "The billing system is busy, try again shortly."),
            >= 400 and < 500 => new BillingException(502, "The billing system is not available for this request."),
            _ => new BillingException(502, "The billing system failed to answer."),
        };
    }

    private async Task<T> Call<T, TErr>(string action, Func<Task<T>> call, Func<TErr, string?> describe) where TErr : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            string? reason = describe(ex.Error);
            if (string.IsNullOrWhiteSpace(reason) && ex.Error.TryGetRawError(out var raw)) reason = Short(raw.ReadAsString());
            _logger.LogWarning("Maxio {Action} failed with {Status}: {Reason}", action, (int)ex.StatusCode, reason);
            throw Translate((int)ex.StatusCode, reason, action);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Boundary(action, ex);
        }
    }

    private async Task<T> Call<T>(string action, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Boundary(action, ex);
        }
    }

    private BillingException Boundary(string action, Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> raw:
                var body = Short(raw.Error.ReadAsString());
                _logger.LogWarning("Maxio {Action} failed with {Status}: {Body}", action, (int)raw.StatusCode, body);
                return Translate((int)raw.StatusCode, body, action);
            case ResponseDeserializationException de:
                _logger.LogError(de, "Maxio {Action} returned an unreadable body ({Status})", action, (int)de.StatusCode);
                return (int)de.StatusCode is >= 400 and < 500
                    ? Translate((int)de.StatusCode, null, action)
                    : new BillingException(502, "The billing system returned a response that could not be processed.");
            case ApiException api:
                _logger.LogWarning("Maxio {Action} failed with {Status}", action, (int)api.StatusCode);
                return Translate((int)api.StatusCode, null, action);
            case SdkTimeoutException te:
                _logger.LogError(te, "Maxio {Action} timed out", action);
                return new BillingException(504, "The billing system did not answer in time; the outcome of the request is unknown, check the subscription before retrying.");
            case SdkConnectionException ce:
                _logger.LogError(ce, "Maxio {Action} could not reach the billing system", action);
                return new BillingException(503, "The billing system could not be reached.");
            case AuthSchemeException ae:
                _logger.LogError(ae, "Maxio {Action} credentials rejected", action);
                return new BillingException(502, "The billing system is not available.");
            default:
                _logger.LogError(ex, "Maxio {Action} failed unexpectedly", action);
                return new BillingException(502, "The billing system failed to answer.");
        }
    }

    private static string? Short(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        return text.Length > 300 ? text[..300] : text;
    }

    private static IDisposable Claim(string key)
    {
        if (!_claims.TryAdd(key, 0))
            throw new BillingException(409, "An identical request is already being processed.");
        return new Releaser(key);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly string _key;
        public Releaser(string key) => _key = key;
        public void Dispose() => _claims.TryRemove(_key, out _);
    }

    // ------------------------------------------------------------------ shopper -> customer

    private async Task<int> ResolveCustomerAsync(string? username, bool createIfMissing, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new BillingException(401, "The token carries no user name.");
        var user = await _userManager.FindByNameAsync(username);
        if (user == null)
            throw new BillingException(401, "The signed-in user no longer exists.");

        var reference = user.Id;
        var existing = await FindCustomerAsync(reference, ct);
        if (existing != null) return existing.Value;
        if (!createIfMissing)
            throw new BillingException(404, "Subscription not found.");

        using var claim = Claim($"customer:{reference}");
        existing = await FindCustomerAsync(reference, ct); // another request may have created it meanwhile
        if (existing != null) return existing.Value;

        var email = string.IsNullOrWhiteSpace(user.Email) ? username : user.Email!;
        var firstName = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        var body = new CreateCustomerRequest
        {
            Customer = new CreateCustomer
            {
                FirstName = firstName,
                LastName = "eShopOnWeb shopper",
                Email = email,
                Reference = reference,
            }
        };
        try
        {
            var created = await Call("create customer",
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest { Body = body }, cancellationToken: ct),
                (CreateCustomerError e) => e.TryGetCustomerErrorResponse1(out var c) ? c.ToString() : null);
            return created.Customer.Id ?? throw new BillingException(502, "The billing system returned no customer id.");
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 503 or 504)
        {
            // outcome unknown: settle by re-reading the customer by its reference
            var settled = await FindCustomerAsync(reference, ct);
            if (settled != null) return settled.Value;
            throw;
        }
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var found = await Call("read customer",
                () => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return found.Customer.Id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Subscription> OwnedSubscriptionAsync(string? username, int subscriptionId, CancellationToken ct)
    {
        var customerId = await ResolveCustomerAsync(username, false, ct);
        try
        {
            var sub = (await Call("read subscription",
                () => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct))).Subscription;
            if (sub?.Customer?.Id != customerId)
                throw new BillingException(404, "Subscription not found.");
            return sub;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    // ------------------------------------------------------------------ plans

    private static PlanDto ToPlan(Product p) => new()
    {
        Id = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        Description = p.Description,
        PriceInCents = p.PriceInCents ?? 0,
        Price = ((p.PriceInCents ?? 0) / 100m).ToString("0.00", CultureInfo.InvariantCulture),
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.ToString(),
        Brand = p.ProductFamily?.Name,
    };

    private async Task<(List<Product> Plans, bool Truncated)> SubscribablePlansAsync(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var p = page;
            var batch = await Call("list plans",
                () => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PAGE_SIZE }, cancellationToken: ct));
            if (batch.Count == 0) return (plans, false);
            foreach (var item in batch)
            {
                var product = item.Product;
                if (product != null && product.ArchivedAt == null && product.RequireCreditCard != true
                    && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product);
            }
        }
        return (plans, true);
    }

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        var (plans, truncated) = await SubscribablePlansAsync(ct);
        return new PlanListDto { Plans = plans.Select(ToPlan).ToList(), Truncated = truncated };
    }

    private async Task<Product> RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await SubscribablePlansAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(503, "The plan catalog could not be fully read, try again later.");
        throw new BillingException(404, $"Plan '{handle}' is not a plan you can subscribe to.");
    }

    // ------------------------------------------------------------------ subscriptions

    public async Task<SubscriptionDto> SubscribeAsync(string? username, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlanAsync(planHandle, ct);
        var customerId = await ResolveCustomerAsync(username, true, ct);

        using var claim = Claim($"subscribe:{customerId}:{plan.Handle}");

        var site = (await Call("read site", () => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var attemptReference = Guid.NewGuid().ToString("N");
        var body = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscription
            {
                ProductHandle = plan.Handle,
                CustomerId = customerId,
                PaymentCollectionMethod = method,
                Reference = attemptReference,
            }
        };

        Subscription? created;
        try
        {
            created = (await Call("create subscription",
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest { Body = body }, cancellationToken: ct),
                (CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null)).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 503 or 504)
        {
            // outcome unknown: look the subscription up by the per-attempt reference
            created = await TryFindByReference(attemptReference, ct);
            if (created == null) throw;
        }
        if (created?.Id == null) throw new BillingException(502, "The billing system returned no subscription.");
        return await ToDtoAsync(created, ct);
    }

    private async Task<Subscription?> TryFindByReference(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return found.Subscription;
        }
        catch (Exception) { return null; }
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, CancellationToken ct)
    {
        var balance = sub.BalanceInCents ?? 0;
        var owes = balance > 0;
        if (sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.SoftFailure)
            owes = true;

        if (!owes && sub.Id != null)
        {
            // open invoices with money due also count as owing
            var complete = false;
            for (var page = 1; page <= MAX_PAGES && !owes; page++)
            {
                var p = page;
                var invoices = (await Call("list invoices",
                    () => _client.Invoices.ListInvoices(new ListInvoicesRequest
                    {
                        SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = p, PerPage = PAGE_SIZE
                    }, cancellationToken: ct))).Invoices;
                if (invoices.Count == 0) { complete = true; break; }
                owes = invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0);
            }
            if (!owes && !complete)
                owes = true; // a partial walk never proves "owes nothing"
        }

        return new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            State = sub.State?.ToString(),
            PlanId = sub.Product?.Id,
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            BalanceInCents = balance,
            Paid = !owes,
            CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
            NextAssessmentAt = sub.NextAssessmentAt,
            CancelAtEndOfPeriod = sub.CancelAtEndOfPeriod ?? false,
            CanceledAt = sub.CanceledAt,
            OnHoldAt = sub.OnHoldAt,
        };
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string? username, int subscriptionId, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(username, subscriptionId, ct);
        return await ToDtoAsync(sub, ct);
    }

    private static bool Is(Subscription sub, SubscriptionState state) => sub.State == state;

    private async Task<SubscriptionDto> Reload(int subscriptionId, CancellationToken ct)
    {
        var sub = (await Call("read subscription",
            () => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct))).Subscription;
        return await ToDtoAsync(sub!, ct);
    }

    public async Task<SubscriptionDto> PauseAsync(string? username, int subscriptionId, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(username, subscriptionId, ct);
        if (Is(sub, SubscriptionState.OnHold))
            throw new BillingException(409, "The subscription is already paused.");
        if (Is(sub, SubscriptionState.Canceled) || Is(sub, SubscriptionState.Expired))
            throw new BillingException(409, $"A {sub.State} subscription cannot be paused.");
        await Settle("pause subscription", subscriptionId, ct, async () =>
            (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription,
            (PauseSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null,
            s => Is(s, SubscriptionState.OnHold));
        return await Reload(subscriptionId, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string? username, int subscriptionId, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(username, subscriptionId, ct);
        if (!Is(sub, SubscriptionState.OnHold))
            throw new BillingException(409, "Only a paused subscription can be resumed.");
        await Settle("resume subscription", subscriptionId, ct, async () =>
            (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription,
            (ResumeSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null,
            s => !Is(s, SubscriptionState.OnHold));
        return await Reload(subscriptionId, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string? username, int subscriptionId, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(username, subscriptionId, ct);
        if (Is(sub, SubscriptionState.Canceled))
            throw new BillingException(409, "The subscription is already cancelled.");
        await Settle("cancel subscription", subscriptionId, ct, async () =>
            (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription,
            (CancelSubscriptionError e) => e.TryGetCancelSubscriptionErrorResponse(out var r) ? r.ToString() : null,
            s => Is(s, SubscriptionState.Canceled));
        return await Reload(subscriptionId, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string? username, int subscriptionId, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(username, subscriptionId, ct);
        if (!Is(sub, SubscriptionState.Canceled))
            throw new BillingException(409, "Only a cancelled subscription can be restarted.");
        await Settle("restart subscription", subscriptionId, ct, async () =>
            (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, cancellationToken: ct)).Subscription,
            (ReactivateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null,
            s => !Is(s, SubscriptionState.Canceled));
        return await Reload(subscriptionId, ct);
    }

    public async Task<SubscriptionDto> SwitchPlanAsync(string? username, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlanAsync(planHandle, ct);
        var sub = await OwnedSubscriptionAsync(username, subscriptionId, ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");

        if (Is(sub, SubscriptionState.Canceled))
        {
            await Settle("switch plan", subscriptionId, ct, async () =>
                (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                }, cancellationToken: ct)).Subscription,
                (UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null,
                s => s.Product?.Handle == plan.Handle);
        }
        else if (Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing))
        {
            await Settle("switch plan", subscriptionId, ct, async () =>
                (await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true },
                    },
                }, cancellationToken: ct)).Subscription,
                (MigrateSubscriptionProductError e) => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null,
                s => s.Product?.Handle == plan.Handle);
        }
        else
        {
            throw new BillingException(409, $"The plan cannot be switched while the subscription is {sub.State}.");
        }
        return await Reload(subscriptionId, ct);
    }

    /// <summary>
    /// Runs a state-changing call. When the connection fails after Maxio may have acted, the subscription is
    /// re-read and the write counts as done if <paramref name="applied"/> holds.
    /// </summary>
    private async Task Settle<TErr>(string action, int subscriptionId, CancellationToken ct,
        Func<Task<Subscription?>> call, Func<TErr, string?> describe, Func<Subscription, bool> applied) where TErr : ApiError
    {
        try
        {
            await Call(action, call, describe);
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 503 or 504)
        {
            try
            {
                var current = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
                if (current != null && applied(current)) return;
            }
            catch (Exception) { /* fall through to the original failure */ }
            throw;
        }
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDto> UsageAsync(string? username, int subscriptionId, DateOnly date, CancellationToken ct)
    {
        var sub = await OwnedSubscriptionAsync(username, subscriptionId, ct);
        var offset = (sub.CreatedAt ?? sub.CurrentPeriodEndsAt ?? DateTimeOffset.UtcNow).Offset;
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), offset);
        var end = start.AddDays(1);

        var components = await Call("list components",
            () => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));

        var result = new UsageDto { Date = date };
        foreach (var component in components.Select(c => c.Component)
                     .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = component!.ComponentId!.Value;
            var dto = new UsageComponentDto { ComponentId = componentId, Name = component.Name, UnitName = component.UnitName };
            var complete = false;
            for (var page = 1; page <= MAX_PAGES; page++)
            {
                var p = page;
                var usages = await Call("list usage",
                    () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = subscriptionId,
                        ComponentId = componentId,
                        SinceDate = start,
                        UntilDate = end,
                        Page = p,
                        PerPage = PAGE_SIZE,
                    }, cancellationToken: ct));
                if (usages.Count == 0) { complete = true; break; }
                foreach (var u in usages.Select(x => x.Usage).Where(x => x != null))
                {
                    var at = u!.CreatedAt;
                    if (at == null) continue;
                    var local = at.Value.ToOffset(offset);
                    if (local < start || local >= end) continue;
                    var qty = ParseQuantity(u.Quantity);
                    dto.Records.Add(new UsageRecordDto { Id = u.Id, RecordedAt = local, Quantity = qty, Memo = u.Memo });
                    dto.Quantity += qty;
                }
            }
            if (!complete) result.Truncated = true;
            result.Components.Add(dto);
        }
        return result;
    }

    private static decimal ParseQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        if (monthlyPrice == null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a positive amount with at most 2 decimals.");

        var brands = await _brandRepository.ListAsync(ct);
        var catalogBrand = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand == null)
            throw new BillingException(400, $"Unknown brand '{brand}'. Brands in the catalog: {string.Join(", ", brands.Select(b => b.Brand))}.");

        using var claim = Claim($"plan:{Slug(catalogBrand.Brand)}:{Slug(name)}");

        var familyId = await EnsureFamilyAsync(catalogBrand.Brand, ct);
        var handle = $"{Slug(catalogBrand.Brand)}-{Slug(name)}";
        var body = new CreateProductRequest
        {
            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name.Trim(),
                    Handle = handle,
                    Description = $"{name.Trim()} ({catalogBrand.Brand})",
                    PriceInCents = (long)(monthlyPrice.Value * 100m),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    RequireCreditCard = false,
                }
            }
        };
        try
        {
            var created = (await Call("create plan", () => _client.Products.CreateProduct(body, cancellationToken: ct),
                (CreateProductError e) => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null)).Product;
            return ToPlan(created);
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 503 or 504)
        {
            try
            {
                var found = await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct);
                if (found.Product != null) return ToPlan(found.Product);
            }
            catch (Exception) { /* fall through to the original failure */ }
            throw;
        }
    }

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        var families = await Call("list brands",
            () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var existing = families.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase));
        if (existing?.Id != null) return existing.Id.Value;

        var created = await Call("create brand",
            () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand, Handle = Slug(brand) }
                }
            }, cancellationToken: ct),
            (CreateProductFamilyError e) => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null);
        return created.ProductFamily.Id ?? throw new BillingException(502, "The billing system returned no brand id.");
    }

    private static string Slug(string text)
    {
        var chars = text.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        return string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "currency is required.");
        if (price == null || price <= 0 || decimal.Round(price.Value, 2) != price)
            throw new BillingException(400, "price must be a positive amount with at most 2 decimals.");
        var code = currency.Trim().ToUpperInvariant();

        var site = (await Call("read site", () => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        IReadOnlyList<string> allowed = site?.NonPrimaryCurrencies ?? Array.Empty<string>();
        if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"Currency '{code}' is not enabled for pricing. Allowed: {string.Join(", ", allowed)}.");

        var product = (await Call("read plan",
            () => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        var pricePointId = product.DefaultProductPricePointId
                           ?? throw new BillingException(409, "The plan has no default price point.");

        using var claim = Claim($"currency:{planId}:{code}");

        var existing = await ReadPricePoint(planId, pricePointId, ct);
        if (existing.CurrencyPrices?.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) == true)
            throw new BillingException(409, $"The plan already has a price in {code}.");

        var whole = (int)Math.Round(price.Value, MidpointRounding.AwayFromZero);
        var createdPrices = (await Call("add currency price",
            () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = code, Price = whole, Role = CurrencyPriceRole.Baseline } },
                }
            }, cancellationToken: ct),
            (CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var m) ? m.ToString() : null)).CurrencyPrices;

        var created = createdPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        if (created?.Id == null) throw new BillingException(502, "The billing system returned no currency price.");

        // the create call only takes whole numbers; apply the exact amount
        if ((decimal)(created.Price ?? 0) != price.Value)
        {
            await Call("set currency price",
                () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = created.Id.Value, Price = (double)price.Value } },
                    }
                }, cancellationToken: ct),
                (UpdateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out var m) ? m.ToString() : null);
        }

        var verified = (await ReadPricePoint(planId, pricePointId, ct)).CurrencyPrices?
            .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        var stored = (decimal)(verified?.Price ?? 0);
        if (stored != price.Value)
            throw new BillingException(502, $"The billing system stored {stored} {code} instead of the requested {price.Value}; check the plan's {code} price.");
        return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = stored };
    }

    private async Task<ProductPricePoint> ReadPricePoint(int planId, int pricePointId, CancellationToken ct) =>
        (await Call("read price point", () => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId,
            PricePointId = pricePointId,
            CurrencyPrices = true,
        }, cancellationToken: ct))).PricePoint;

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int subscriptionId, DateOnly date, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = (await Call("read subscription",
                () => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct))).Subscription;
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!(Is(sub, SubscriptionState.Active) || Is(sub, SubscriptionState.Trialing)))
            throw new BillingException(409, $"The next billing date cannot be set while the subscription is {sub.State}.");

        var offset = (sub.CurrentPeriodEndsAt ?? sub.CreatedAt ?? DateTimeOffset.UtcNow).Offset;
        var when = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        if (when <= DateTimeOffset.UtcNow)
            throw new BillingException(400, "The next billing date must be in the future.");

        var updated = (await Call("set next billing date",
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } },
            }, cancellationToken: ct),
            (UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var l) ? Reasons(l) : null)).Subscription;

        var applied = DateOnly.FromDateTime(updated?.CurrentPeriodEndsAt?.ToOffset(offset).DateTime ?? DateTime.MinValue);
        if (applied != date)
            throw new BillingException(502, "The billing system did not apply the requested billing date.");
        return new NextBillingDateDto { SubscriptionId = subscriptionId, NextBillingDate = date };
    }
}
