using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class MaxioBillingGatewayTests
{
    private const string Reference = "eshop-sub-test";

    private static MaxioBillingGateway CreateGateway(StubHandler stub)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance },
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var settings = Options.Create(new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family",
        });
        return new MaxioBillingGateway(client, settings, NullLogger<MaxioBillingGateway>.Instance);
    }

    private static HttpResponseMessage Site() => StubHandler.Json(HttpStatusCode.OK, StubHandler.SiteJson);

    [Fact]
    public async Task ListPlans_ReadsFamilyByHandle_AndSkipsArchivedProducts()
    {
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK,
            "[" + StubHandler.ProductJson(1, "basic-plan") + "," + StubHandler.ProductJson(2, "old-plan", archived: true) + "," +
            StubHandler.ProductJson(3, "eshop-pro") + "]"));

        var catalog = await CreateGateway(stub).ListPlansAsync(CancellationToken.None);

        Assert.False(catalog.IsPartial);
        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, catalog.Plans.Select(p => p.Handle).ToArray());
        Assert.Equal(2900, catalog.Plans[0].PriceInCents);
        Assert.Equal("month", catalog.Plans[0].IntervalUnit);
        var request = Assert.Single(stub.Requests);
        Assert.StartsWith("/product_families/handle%3Atest-family/products.json", request.PathAndQuery);
        Assert.Contains("per_page=200", request.PathAndQuery);
    }

    [Fact]
    public async Task ListPlans_StopsAtPageCap_AndReportsPartial()
    {
        var fullPage = "[" + string.Join(",", Enumerable.Range(1, MaxioBillingGateway.PlansPageSize)
            .Select(i => StubHandler.ProductJson(i, "plan-" + i))) + "]";
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, fullPage));

        var catalog = await CreateGateway(stub).ListPlansAsync(CancellationToken.None);

        Assert.True(catalog.IsPartial);
        Assert.Equal(MaxioBillingGateway.MaxPlanPages, stub.Requests.Count);
    }

    [Fact]
    public async Task ListPlans_UnknownFamily_IsMisconfiguration()
    {
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.NotFound, "\"Not Found\""));

        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => CreateGateway(stub).ListPlansAsync(CancellationToken.None));

        Assert.Equal(BillingFailureKind.Misconfigured, ex.Kind);
    }

    [Fact]
    public async Task CreateSubscription_SendsHandleCustomerReferenceAndInvoiceCollection_ExactlyOnce()
    {
        var stub = new StubHandler(req => req.RequestUri!.AbsolutePath == "/site.json"
            ? Site()
            : StubHandler.Json(HttpStatusCode.Created, StubHandler.SubscriptionJson(501, Reference)));

        var created = await CreateGateway(stub).CreateSubscriptionAsync(42, "eshop-pro", Reference, CancellationToken.None);

        Assert.Equal(501, created.Id);
        Assert.Equal("active", created.State);
        Assert.Equal(29900, created.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 12, 11, 50, 34, TimeSpan.FromHours(-5)), created.NextBillingAt);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
        var body = stub.Requests.Single(r => r.Method == HttpMethod.Post).Body!;
        Assert.Contains("\"product_handle\":\"eshop-pro\"", body);
        Assert.Contains("\"customer_id\":42", body);
        Assert.Contains($"\"reference\":\"{Reference}\"", body);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", body);
    }

    [Fact]
    public async Task CreateSubscription_ConnectionFails_IsSettledByReference_WithoutResend()
    {
        var stub = new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/site.json" => Site(),
            "/subscriptions.json" => throw new HttpRequestException("connection reset"),
            "/subscriptions/lookup.json" => StubHandler.Json(HttpStatusCode.OK, StubHandler.SubscriptionJson(777, Reference)),
            _ => throw new InvalidOperationException(req.RequestUri.ToString()),
        });

        var settled = await CreateGateway(stub).CreateSubscriptionAsync(42, "eshop-pro", Reference, CancellationToken.None);

        Assert.Equal(777, settled.Id);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.Contains($"reference={Reference}", stub.Requests.Single(r => r.PathAndQuery.StartsWith("/subscriptions/lookup.json")).PathAndQuery);
    }

    [Fact]
    public async Task CreateSubscription_ConnectionFails_AndNotFoundYet_IsUnknownNotFailed()
    {
        var stub = new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/site.json" => Site(),
            "/subscriptions.json" => throw new HttpRequestException("connection reset"),
            "/subscriptions/lookup.json" => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => throw new InvalidOperationException(req.RequestUri.ToString()),
        });

        await Assert.ThrowsAsync<BillingOutcomeUnknownException>(
            () => CreateGateway(stub).CreateSubscriptionAsync(42, "eshop-pro", Reference, CancellationToken.None));
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task CreateSubscription_ServerError_IsNotResent_AndIsSettledByReference()
    {
        var stub = new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/site.json" => Site(),
            "/subscriptions.json" => StubHandler.Json(HttpStatusCode.ServiceUnavailable, "{}"),
            "/subscriptions/lookup.json" => StubHandler.Json(HttpStatusCode.OK, StubHandler.SubscriptionJson(778, Reference)),
            _ => throw new InvalidOperationException(req.RequestUri.ToString()),
        });

        var settled = await CreateGateway(stub).CreateSubscriptionAsync(42, "eshop-pro", Reference, CancellationToken.None);

        Assert.Equal(778, settled.Id);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json")); // MaxRetries = 0, even on 503
    }

    [Fact]
    public async Task CreateSubscription_Validation422_IsDefiniteRejection_CarryingProviderErrors()
    {
        var stub = new StubHandler(req => req.RequestUri!.AbsolutePath == "/site.json"
            ? Site()
            : StubHandler.Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file for the $299.00 balance"]}"""));

        var ex = await Assert.ThrowsAsync<BillingProviderException>(
            () => CreateGateway(stub).CreateSubscriptionAsync(42, "eshop-pro", Reference, CancellationToken.None));

        Assert.Equal(BillingFailureKind.Rejected, ex.Kind);
        Assert.Equal(422, ex.ProviderStatusCode);
        Assert.Contains("No payment method was on file for the $299.00 balance", ex.ProviderErrors);
        Assert.Equal(0, stub.Count(HttpMethod.Get, "/subscriptions/lookup.json"));
    }

    [Fact]
    public async Task EnsureCustomer_ExistingReference_DoesNotCreate()
    {
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK, """{"customer":{"id":55,"reference":"demouser@microsoft.com"}}"""));

        var id = await CreateGateway(stub).EnsureCustomerAsync(
            new BillingCustomerProfile("demouser@microsoft.com", "demouser@microsoft.com", "Demouser", "Shopper"), CancellationToken.None);

        Assert.Equal(55, id);
        Assert.Equal(0, stub.Count(HttpMethod.Post, "/customers.json"));
    }

    [Fact]
    public async Task EnsureCustomer_CreateConnectionFails_IsSettledByReference()
    {
        var lookups = 0;
        var stub = new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/customers/lookup.json" => Interlocked.Increment(ref lookups) == 1
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : StubHandler.Json(HttpStatusCode.OK, """{"customer":{"id":56,"reference":"jane.doe@example.com"}}"""),
            "/customers.json" => throw new HttpRequestException("connection reset"),
            _ => throw new InvalidOperationException(req.RequestUri.ToString()),
        });

        var id = await CreateGateway(stub).EnsureCustomerAsync(
            new BillingCustomerProfile("jane.doe@example.com", "jane.doe@example.com", "Jane", "Doe"), CancellationToken.None);

        Assert.Equal(56, id);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/customers.json"));
        var body = stub.Requests.Single(r => r.Method == HttpMethod.Post).Body!;
        Assert.Contains("\"reference\":\"jane.doe@example.com\"", body);
        Assert.Contains("\"first_name\":\"Jane\"", body);
    }

    [Fact]
    public async Task FindCustomer_NotFound_ReturnsNull()
    {
        var stub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Null(await CreateGateway(stub).FindCustomerIdAsync("nobody@example.com", CancellationToken.None));
    }

    [Fact]
    public async Task BadCredentials_AreMisconfiguration_NotCallerError()
    {
        var stub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<BillingProviderException>(
            () => CreateGateway(stub).ListCustomerSubscriptionsAsync(1, CancellationToken.None));

        Assert.Equal(BillingFailureKind.Misconfigured, ex.Kind);
    }
}
