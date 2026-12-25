using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

internal sealed record BillingSite(int Id, string Currency, CollectionMethod InvoiceCollectionMethod);
internal sealed record ProviderSubscription(string Reference, SubscriptionDto View);
internal sealed record PageResult<T>(IReadOnlyList<T> Items, bool IsPartial);

internal sealed class ProviderFailure(string operation, int? status = null, bool notFound = false, bool timeout = false,
    bool notSent = false) : Exception("Maxio billing operation did not return a usable result.")
{
    public string Operation { get; } = operation;
    public int? Status { get; } = status;
    public bool NotFound { get; } = notFound;
    public bool Timeout { get; } = timeout;
    public bool DefinitelyRejected => notSent || Status is 400 or 401 or 403 or 404 or 422;
}

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings,
    IHostEnvironment environment, ILogger<MaxioGateway> logger)
{
    private const int PageSize = 50;
    private const int MaxPages = 10;

    public Task<BillingSite> ReadSiteAsync(CancellationToken ct) => RunAsync("ReadSite", async () =>
    {
        var site = (await client.Sites.ReadSite(cancellationToken: ct))?.Site;
        if (site?.Id is not > 0 || string.IsNullOrWhiteSpace(site.Currency) ||
            (!string.IsNullOrWhiteSpace(settings.Subdomain) && !string.Equals(site.Subdomain, settings.Subdomain, StringComparison.OrdinalIgnoreCase)) ||
            (environment.IsDevelopment() && site.Test != true))
            throw new ProviderFailure("ReadSite");
        return new BillingSite(site.Id.Value, site.Currency,
            site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice);
    });

    public async Task<PlanList> ListPlansAsync(BillingSite site, CancellationToken ct)
    {
        var pages = await ReadPagesAsync("ListProductsForProductFamily", async page =>
        {
            var result = await client.ProductFamilies.ListProductsForProductFamily(new()
            {
                ProductFamilyId = "handle:" + settings.ProductFamilyHandle,
                Page = page,
                PerPage = PageSize,
                IncludeArchived = false
            }, cancellationToken: ct);
            return result?.Select(x => x?.Product ?? throw new ProviderFailure("ListProductsForProductFamily")).ToArray()
                ?? throw new ProviderFailure("ListProductsForProductFamily");
        }, product => product.Id, ct);

        return new PlanList(pages.Items.Where(p => p.Id is > 0 && p.ArchivedAt is null && p.RequireCreditCard == false &&
                (p.ProductFamily is null || p.ProductFamily.Handle == settings.ProductFamilyHandle) &&
                !string.IsNullOrWhiteSpace(p.Handle) && !string.IsNullOrWhiteSpace(p.Name) &&
                p.PriceInCents is >= 0 && p.Interval is > 0 && p.IntervalUnit?.IsKnownValue() == true)
            .Select(p => new PlanDto(p.Handle!, p.Name!, p.Description, p.PriceInCents!.Value,
                site.Currency, p.Interval!.Value, p.IntervalUnit!.Value)).ToArray(), pages.IsPartial);
    }

    public Task<int?> FindCustomerAsync(string reference, CancellationToken ct) =>
        FindAsync<int?>(() => RunAsync<int?>("ReadCustomerByReference", async () => CheckCustomer(
            (await client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct))?.Customer,
            reference, "ReadCustomerByReference")));

    public Task<int?> CreateCustomerAsync(string reference, string email, CancellationToken ct) =>
        RunAsync<int?>("CreateCustomer", async () => CheckCustomer((await client.Customers.CreateCustomer(new()
        {
            Body = new() { Customer = new() { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference } }
        }, cancellationToken: ct))?.Customer, reference, "CreateCustomer"));

    public Task<ProviderSubscription?> FindSubscriptionAsync(string reference, int customerId, string handle, CancellationToken ct) =>
        FindAsync<ProviderSubscription?>(() => RunAsync<ProviderSubscription?>("FindSubscription", async () => CheckSubscription(
            (await client.Subscriptions.FindSubscription(new() { Reference = reference }, cancellationToken: ct))?.Subscription,
            reference, customerId, handle, "FindSubscription")));

    public Task<ProviderSubscription?> CreateSubscriptionAsync(BillingSite site, string reference,
        int customerId, string handle, CancellationToken ct) =>
        RunAsync<ProviderSubscription?>("CreateSubscription", async () => CheckSubscription((await client.Subscriptions.CreateSubscription(new()
        {
            Body = new() { Subscription = new()
            {
                ProductHandle = handle, CustomerId = customerId, Reference = reference,
                PaymentCollectionMethod = site.InvoiceCollectionMethod
            } }
        }, cancellationToken: ct))?.Subscription, reference, customerId, handle, "CreateSubscription"));

    public async Task<PageResult<ProviderSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        const string operation = "ListSubscriptions";
        var pages = await ReadPagesAsync(operation, async page =>
        {
            var result = await client.Subscriptions.ListSubscriptions(new()
            {
                CustomerId = customerId, Page = page, PerPage = PageSize, Sort = SubscriptionSort.Id
            }, cancellationToken: ct);
            return result?.Select(x => x?.Subscription ?? throw new ProviderFailure(operation)).ToArray()
                ?? throw new ProviderFailure(operation);
        }, subscription => subscription.Id, ct);

        // A provider-side filter is not an authorization check. Do not project foreign rows.
        var owned = pages.Items.Where(s => s.Customer?.Id == customerId && s.Id is > 0 &&
            !string.IsNullOrWhiteSpace(s.Reference) && !string.IsNullOrWhiteSpace(s.Product?.Handle));
        return new PageResult<ProviderSubscription>(owned.Select(Project).ToArray(), pages.IsPartial);
    }

    private async Task<PageResult<T>> ReadPagesAsync<T>(string operation, Func<int, Task<T[]>> read,
        Func<T, int?> id, CancellationToken ct)
    {
        var items = new List<T>();
        var seen = new HashSet<int>();
        for (var page = 1; page <= MaxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await RunAsync(operation, () => read(page));
            if (batch.Length == 0) return new PageResult<T>(items, false);
            // Duplicated pages can indicate an ignored paging parameter or a shifting result set.
            if (batch.Any(item => id(item) is not int key || key <= 0 || !seen.Add(key))) break;
            items.AddRange(batch);
        }
        logger.LogWarning("Maxio billing operation {Operation} returned a partial list", operation);
        return new PageResult<T>(items, true);
    }

    private static int CheckCustomer(Customer? customer, string reference, string operation) =>
        customer?.Id is > 0 && customer.Reference == reference ? customer.Id.Value : throw new ProviderFailure(operation);

    private static ProviderSubscription CheckSubscription(Subscription? subscription, string reference,
        int customerId, string handle, string operation) =>
        subscription?.Id is > 0 && subscription.Reference == reference && subscription.Customer?.Id == customerId &&
        subscription.Product?.Handle == handle ? Project(subscription) : throw new ProviderFailure(operation);

    private static ProviderSubscription Project(Subscription s) => new(s.Reference!, new SubscriptionDto(
        s.Id!.Value, s.Product!.Handle!, s.Product.Name, s.ProductPriceInCents, s.Currency,
        s.Product.Interval, s.Product.IntervalUnit?.Value, s.State?.Value,
        s.State?.Value is "canceled" or "expired" ? null : s.CurrentPeriodEndsAt, s.NextAssessmentAt));

    private static async Task<T> FindAsync<T>(Func<Task<T>> read)
    {
        try { return await read(); }
        catch (ProviderFailure e) when (e.NotFound) { return default!; }
    }

    private async Task<T> RunAsync<T>(string operation, Func<Task<T>> call)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = await call();
            logger.LogInformation("Maxio billing operation {Operation} completed in {ElapsedMs} ms (trace {Trace})",
                operation, Stopwatch.GetElapsedTime(started).TotalMilliseconds, Activity.Current?.TraceId);
            return result;
        }
        catch (SdkException e)
        {
            var status = e is ApiException api ? (int?)api.StatusCode : null;
            var notFound = e is ApiException && e is not ResponseDeserializationException && status == (int)HttpStatusCode.NotFound;
            if (!notFound || operation is not ("FindSubscription" or "ReadCustomerByReference"))
                logger.LogWarning("Maxio billing operation {Operation} returned {FailureKind} with HTTP {Status} (trace {Trace})",
                    operation, e.GetType().Name, status, Activity.Current?.TraceId);
            throw new ProviderFailure(operation, status, notFound, e is SdkTimeoutException, e is AuthSchemeException);
        }
    }
}
