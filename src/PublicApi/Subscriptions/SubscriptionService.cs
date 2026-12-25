using System;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Coordinates one enrollment per user and product. Maxio remains the source of billing data.
/// </summary>
public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly MaxioOptions _options;
    private readonly ISubscriptionIdempotencyStore _operations;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioClient maxio, IOptions<MaxioOptions> options,
        ISubscriptionIdempotencyStore operations, UserManager<ApplicationUser> users,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _options = options.Value;
        _operations = operations;
        _users = users;
        _logger = logger;
    }

    public Task<IResult> GetPlansAsync(CancellationToken cancellationToken) => SafeAsync(async () =>
    {
        var products = await _maxio.GetProductsAsync(cancellationToken);
        var site = await _maxio.GetSiteAsync(cancellationToken);
        var collectionMethod = InvoiceCollectionMethod(site);
        return Results.Ok(new
        {
            currency = site.Currency,
            paymentCollectionMethod = collectionMethod,
            billingNotice = "No payment method is collected. Charges are invoiced for payment separately; they are not charged automatically.",
            plans = products.Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new
                {
                    handle = p.Handle, name = p.Name, priceInCents = p.PriceInCents,
                    interval = p.Interval, intervalUnit = p.IntervalUnit,
                    initialChargeInCents = p.InitialChargeInCents, trialPriceInCents = p.TrialPriceInCents,
                    trialInterval = p.TrialInterval, trialIntervalUnit = p.TrialIntervalUnit,
                    requireCreditCard = p.RequireCreditCard
                })
        });
    }, cancellationToken);

    public Task<IResult> SubscribeAsync(ClaimsPrincipal principal, string? productHandle, bool acknowledgeInvoiceBilling, CancellationToken cancellationToken) => SafeAsync(async () =>
    {
        if (!acknowledgeInvoiceBilling)
            return Results.BadRequest(new { error = "Invoice billing must be acknowledged; no payment method is collected." });
        if (string.IsNullOrWhiteSpace(productHandle) || productHandle.Length > 200)
            return Results.BadRequest(new { error = "A valid productHandle is required." });

        var user = await ResolveUserAsync(principal);
        if (user == null) return Results.Unauthorized();
        // Resolve within the configured family, including archived products so an existing
        // enrollment can still be returned after its plan is no longer sold.
        var products = await _maxio.GetProductsAsync(cancellationToken, includeArchived: true);
        var product = products.FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.Ordinal));
        if (product?.Handle == null)
            return Results.BadRequest(new { error = "The selected plan is not available." });

        // The product ID is resolved live, never configured or hard-coded. It keeps a renamed
        // product tied to the same operation; catalog reseeds require reconciliation.
        var subscriptionKey = OperationKey("subscription", user.Id, product.Id.ToString(CultureInfo.InvariantCulture));
        var existing = await _operations.GetAsync(subscriptionKey, cancellationToken);
        if (existing != null)
        {
            if (existing.Status != SubscriptionIdempotencyStatus.Completed || existing.RemoteId == null)
                return Pending();
            return Results.Ok(ToSubscription(await _maxio.GetSubscriptionAsync(existing.RemoteId.Value, cancellationToken)));
        }

        if (product.ArchivedAt != null)
            return Results.BadRequest(new { error = "The selected plan is not available." });
        if (product.RequireCreditCard == true)
            return Results.BadRequest(new { error = "This integration does not collect the payment method required by this plan." });
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.BadRequest(new { error = "Your account must have an email address." });

        var site = await _maxio.GetSiteAsync(cancellationToken);
        var collectionMethod = InvoiceCollectionMethod(site);
        var customerKey = OperationKey("customer", user.Id);
        var customer = await GetOrCreateCustomerAsync(customerKey, user, cancellationToken);
        if (customer == null) return Pending();
        if (await _operations.TryStartAsync(subscriptionKey, cancellationToken))
        {
            // After committing the claim, let the operation finish even if the caller disconnects.
            // A process crash or ambiguous upstream result leaves Started permanently fail-closed.
            try
            {
                var created = await _maxio.CreateSubscriptionAsync(customer.Value, product.Handle,
                    "eshop-sub-" + Digest(subscriptionKey), collectionMethod, CancellationToken.None);
                if (!await _operations.CompleteAsync(subscriptionKey, created.Id, CancellationToken.None))
                    throw new InvalidOperationException("The enrollment operation could not be completed.");
                return Results.Ok(ToSubscription(created));
            }
            catch
            {
                _logger.LogWarning("Subscription operation {OperationKey} requires reconciliation.", subscriptionKey);
                throw;
            }
        }

        existing = await _operations.GetAsync(subscriptionKey, cancellationToken);
        if (existing?.Status != SubscriptionIdempotencyStatus.Completed || existing.RemoteId == null)
            return Pending();
        var subscription = await _maxio.GetSubscriptionAsync(existing.RemoteId.Value, cancellationToken);
        return Results.Ok(ToSubscription(subscription));
    }, cancellationToken);

    public Task<IResult> GetMineAsync(ClaimsPrincipal principal, CancellationToken cancellationToken) => SafeAsync(async () =>
    {
        var user = await ResolveUserAsync(principal);
        if (user == null) return Results.Unauthorized();
        var customer = await _operations.GetAsync(OperationKey("customer", user.Id), cancellationToken);
        if (customer == null) return Results.Ok(new { subscriptions = Array.Empty<object>() });
        if (customer.Status != SubscriptionIdempotencyStatus.Completed || customer.RemoteId == null)
            return Pending();
        var subscriptions = await _maxio.GetCustomerSubscriptionsAsync(customer.RemoteId.Value, cancellationToken);
        return Results.Ok(new { subscriptions = subscriptions.Select(ToSubscription).ToArray() });
    }, cancellationToken);

    private async Task<long?> GetOrCreateCustomerAsync(string key, ApplicationUser user, CancellationToken cancellationToken)
    {
        if (await _operations.TryStartAsync(key, cancellationToken))
        {
            try
            {
                var customer = await _maxio.CreateCustomerAsync("eshop-user-" + Digest(user.Id), user.Email!, CancellationToken.None);
                if (!await _operations.CompleteAsync(key, customer.Id, CancellationToken.None))
                    throw new InvalidOperationException("The customer operation could not be completed.");
                return customer.Id;
            }
            catch
            {
                _logger.LogWarning("Customer operation {OperationKey} requires reconciliation.", key);
                throw;
            }
        }
        var existing = await _operations.GetAsync(key, cancellationToken);
        return existing?.Status == SubscriptionIdempotencyStatus.Completed ? existing.RemoteId : null;
    }

    private async Task<ApplicationUser?> ResolveUserAsync(ClaimsPrincipal principal)
    {
        var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrEmpty(id)) return await _users.FindByIdAsync(id);
        var name = principal.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : await _users.FindByNameAsync(name);
    }

    // The provider/site identity is part of the key so IDs from another Maxio site cannot be reused.
    private string OperationKey(string kind, params string[] parts)
    {
        var site = !string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? _options.BaseUrl.TrimEnd('/') : $"https://{_options.Subdomain}.chargify.com";
        var input = site + "\n" + kind + "\n" + string.Join("\n", parts);
        return "maxio:" + kind + ":" + Digest(input);
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string InvoiceCollectionMethod(MaxioSite site) => site.RelationshipInvoicingEnabled switch
    {
        true => "remittance",
        false => "invoice",
        _ => throw new InvalidOperationException("Maxio site billing architecture is unavailable.")
    };

    private static object ToSubscription(MaxioSubscription subscription) => new
    {
        id = subscription.Id,
        plan = new { handle = subscription.Product?.Handle, name = subscription.Product?.Name },
        priceInCents = subscription.ProductPriceInCents,
        balanceInCents = subscription.BalanceInCents,
        currency = subscription.Currency,
        paymentCollectionMethod = subscription.PaymentCollectionMethod,
        state = subscription.State,
        nextBillingDate = subscription.CurrentPeriodEndsAt,
        nextAssessmentAt = subscription.NextAssessmentAt
    };

    private static IResult Pending() => Results.Accepted(value: new
    {
        status = "in_progress_or_requires_reconciliation",
        message = "The enrollment is in progress or requires reconciliation. No duplicate request was sent."
    });

    private async Task<IResult> SafeAsync(Func<Task<IResult>> action, CancellationToken cancellationToken)
    {
        try { return await action(); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Maxio request failed with HTTP status {StatusCode}.", (int?)ex.StatusCode);
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway,
                title: "Subscription service is temporarily unavailable.");
        }
        catch (Exception ex)
        {
            // Do not log upstream bodies, request data, credentials, or exception messages.
            _logger.LogError("Subscription operation failed ({ExceptionType}).", ex.GetType().Name);
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway,
                title: "Subscription service is temporarily unavailable.");
        }
    }
}
