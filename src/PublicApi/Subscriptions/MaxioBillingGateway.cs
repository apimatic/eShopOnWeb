using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlan(string PlanHandle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);
public sealed record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool IsPartial);
public sealed record SubscriptionDetails(int Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, string? State, DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt);
public sealed record SubscriptionAccount(IReadOnlyList<SubscriptionDetails> Subscriptions, IReadOnlyList<string> Pending);
public sealed record SubscriptionPending(string PlanHandle, string Phase, string OperationStatus = "pending");

internal sealed class BillingException(int status, string title) : Exception(title)
{
    public int Status { get; } = status;
    public static BillingException InvalidResponse() => new(502, "Billing returned an incomplete or inconsistent response.");
}

internal sealed class MaxioBillingGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> options,
    BillingSiteMode mode, ILogger<MaxioBillingGateway> logger)
{
    private readonly MaxioSettings _settings = options.Value;
    public string Family => _settings.ProductFamilyHandle;

    public async Task<(string Site, string Currency, CollectionMethod? Collection)> VerifySiteAsync(CancellationToken ct)
    {
        var site = (await ReadAsync("ReadSite", () => client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (site is null || !string.Equals(site.Subdomain, _settings.Subdomain, StringComparison.OrdinalIgnoreCase)
            || site.Test != mode.RequireSandbox || string.IsNullOrWhiteSpace(site.Currency))
        {
            logger.LogError("Billing site identity, mode or currency could not be verified.");
            throw new BillingException(503, "Billing site is not available.");
        }
        return (site.Subdomain!.ToLowerInvariant(), site.Currency, site.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            null => null
        });
    }

    public async Task<SubscriptionPlanList> ListPlansAsync(string currency, CancellationToken ct)
    {
        const int pageSize = 100, pageLimit = 10;
        var plans = new List<SubscriptionPlan>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int page = 1; page <= pageLimit; page++)
        {
            var products = await ReadAsync("ListProductsForProductFamily", () =>
                client.ProductFamilies.ListProductsForProductFamily(new()
                {
                    ProductFamilyId = "handle:" + Family, Page = page, PerPage = pageSize, IncludeArchived = false
                }, cancellationToken: ct));
            foreach (var response in products)
            {
                var p = response?.Product ?? throw BillingException.InvalidResponse();
                if (string.IsNullOrWhiteSpace(p.Handle) || !seen.Add(p.Handle))
                    throw BillingException.InvalidResponse();
                if (p.ArchivedAt is null && p.RequireCreditCard == false && p.Taxable != true
                    && p.InitialChargeInCents is null or 0 && p.TrialInterval is null or 0 && p.TrialPriceInCents is null or 0
                    && (p.ExpirationIntervalUnit?.Value == "never" || (p.ExpirationIntervalUnit is null && p.ExpirationInterval is null or 0))
                    && p.Handle.Length <= 255 && !string.IsNullOrWhiteSpace(p.Name) && p.PriceInCents is >= 0
                    && p.Interval is > 0 && p.IntervalUnit?.Value is "day" or "month")
                    plans.Add(new(p.Handle, p.Name, p.Description, p.PriceInCents.Value, currency, p.Interval.Value, p.IntervalUnit.Value));
            }
            if (products.Count < pageSize)
                return new(plans, IsPartial: false);
        }
        logger.LogWarning("Billing plan listing reached its page cap.");
        return new(plans, IsPartial: true);
    }

    public Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct) => ReadAsync<Customer?>("ReadCustomerByReference", async () =>
    {
        var response = await client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct);
        return VerifyCustomer(response.Customer, reference);
    }, allowNotFound: true);

    public async Task<Customer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new()
        {
            Body = new() { Customer = new() { Reference = reference, Email = email, FirstName = firstName, LastName = lastName } }
        }, cancellationToken: ct);
        return VerifyCustomer(response.Customer, reference);
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw BillingException.InvalidResponse();

    public async Task<Subscription?> FindSubscriptionAsync(string reference, string plan, Customer owner, CancellationToken ct)
    {
        var result = await ReadAsync<SubscriptionResponse?>("FindSubscription", () =>
            client.Subscriptions.FindSubscription(new() { Reference = reference }, cancellationToken: ct), allowNotFound: true);
        if (result is not null)
        {
            var subscription = result.Subscription ?? throw BillingException.InvalidResponse();
            if (subscription.Id is not > 0 || subscription.Reference != reference || subscription.Product?.Handle != plan)
                throw BillingException.InvalidResponse();
            if (subscription.Customer is not null)
                return VerifySubscription(subscription, reference, plan, owner);
        }
        // The owner-scoped collection can also settle lookups that omit the nested owner.
        var matches = (await ListSubscriptionsAsync(owner, ct)).Where(s => s.Reference == reference).Take(2).ToArray();
        if (matches.Length == 0 && result is null) return null;
        if (matches.Length != 1 || matches[0].Id is not > 0 || matches[0].Product?.Handle != plan
            || !IsOwned(matches[0], owner, scoped: true) || (result?.Subscription?.Id is int foundId && matches[0].Id != foundId))
            throw BillingException.InvalidResponse();
        return matches[0];
    }

    public async Task<Subscription> CreateSubscriptionAsync(string reference, string plan, Customer owner, CollectionMethod collection, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new() { Subscription = new() { Reference = reference, ProductHandle = plan, CustomerId = owner.Id, PaymentCollectionMethod = collection } }
        }, cancellationToken: ct);
        return VerifySubscription(response.Subscription, reference, plan, owner);
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(Customer owner, CancellationToken ct)
    {
        var rows = await ReadAsync("ListCustomerSubscriptions", () => client.Customers.ListCustomerSubscriptions(
            new() { CustomerId = owner.Id!.Value }, cancellationToken: ct));
        return rows.Select(r => r?.Subscription ?? throw BillingException.InvalidResponse()).ToArray();
    }

    public static bool IsOwned(Subscription subscription, Customer owner, bool scoped = false) =>
        (scoped && subscription.Customer is null) ||
        (subscription.Customer?.Id == owner.Id &&
            (subscription.Customer?.Reference is null || subscription.Customer.Reference == owner.Reference));

    private static Subscription VerifySubscription(Subscription? subscription, string reference, string plan, Customer owner) =>
        subscription is { Id: > 0 } && subscription.Reference == reference && subscription.Product?.Handle == plan
        && IsOwned(subscription, owner) ? subscription : throw BillingException.InvalidResponse();

    public static SubscriptionDetails ToDetails(Subscription s) => new(s.Id!.Value, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents, s.Currency, s.State?.Value, s.NextAssessmentAt, s.CurrentPeriodEndsAt);

    private async Task<T> ReadAsync<T>(string operation, Func<Task<T>> send, bool allowNotFound = false)
    {
        try { return await send(); }
        catch (ApiException ex) when (allowNotFound && ex.StatusCode == HttpStatusCode.NotFound && ex is not ResponseDeserializationException)
        { return default!; }
        catch (SdkException ex) { throw Translate(ex, operation); }
    }

    public BillingException Translate(SdkException ex, string operation)
    {
        int? status = ex is ApiException response ? (int)response.StatusCode : null;
        logger.LogWarning("Maxio operation {Operation} returned {Status} ({Failure}).", operation, status, ex.GetType().Name);
        return (ex, status) switch
        {
            (SdkTimeoutException, _) => new(504, "Billing did not respond in time."),
            (_, 429) => new(503, "Billing is temporarily busy."),
            (_, 422) when operation.StartsWith("Create", StringComparison.Ordinal) => new(422, "Billing declined the signup details."),
            _ => new(502, "Billing could not complete the request.")
        };
    }
}
