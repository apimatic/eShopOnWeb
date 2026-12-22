using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioClientTests
{
    private static MaxioClient CreateClient(FakeHttpMessageHandler handler, MaxioOptions options)
    {
        var httpClient = new HttpClient(handler);
        return new MaxioClient(httpClient, Options.Create(options), NullLogger<MaxioClient>.Instance);
    }

    private static MaxioOptions DefaultOptions() => new()
    {
        ApiKey = "test-api-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "eshop-subscribe"
    };

    [Fact]
    public void ResolveBaseUrl_UsesOverrideVerbatim()
    {
        var options = DefaultOptions();
        options.BaseUrl = "https://custom.maxio.example.com/api";

        var uri = options.ResolveBaseUrl();

        Assert.Equal("https://custom.maxio.example.com/api/", uri.ToString());
    }

    [Fact]
    public void ResolveBaseUrl_DerivesChargifyHostForUs()
    {
        var uri = DefaultOptions().ResolveBaseUrl();

        Assert.Equal("https://test-site.chargify.com/", uri.ToString());
    }

    [Fact]
    public void ResolveBaseUrl_DerivesEbillingHostForEu()
    {
        var options = DefaultOptions();
        options.Environment = "EU";

        var uri = options.ResolveBaseUrl();

        Assert.Equal("https://test-site.ebilling.maxio.com/", uri.ToString());
    }

    [Fact]
    public void ResolveBaseUrl_ThrowsWhenNeitherSubdomainNorBaseUrlConfigured()
    {
        var options = new MaxioOptions { ApiKey = "test-api-key" };

        Assert.Throws<InvalidOperationException>(() => options.ResolveBaseUrl());
    }

    [Fact]
    public async Task Client_SendsBasicAuthHeaderWithApiKeyAndX()
    {
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson("""[{"product_family":{"id":1,"handle":"eshop-subscribe","name":"eShop"}}]""");
        var client = CreateClient(handler, DefaultOptions());

        await client.FindProductFamilyByHandleAsync("eshop-subscribe");

        var authorization = handler.Requests[0].Headers.Authorization;
        Assert.NotNull(authorization);
        Assert.Equal("Basic", authorization!.Scheme);
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization.Parameter!));
        Assert.Equal("test-api-key:x", decoded);
    }

    [Fact]
    public async Task FindProductFamilyByHandle_MatchesHandleAndSkipsArchived()
    {
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson("""
            [
              {"product_family":{"id":1,"handle":"other","name":"Other","archived_at":null}},
              {"product_family":{"id":2,"handle":"eshop-subscribe","name":"eShopSubscribe","archived_at":null}},
              {"product_family":{"id":3,"handle":"eshop-subscribe","name":"Archived","archived_at":"2026-01-01T00:00:00+00:00"}}
            ]
            """);
        var client = CreateClient(handler, DefaultOptions());

        var family = await client.FindProductFamilyByHandleAsync("eshop-subscribe");

        Assert.NotNull(family);
        Assert.Equal(2, family!.Id);
    }

    [Fact]
    public async Task FindProductFamilyByHandle_ReturnsNullWhenNotFound()
    {
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson("[]");
        var client = CreateClient(handler, DefaultOptions());

        var family = await client.FindProductFamilyByHandleAsync("missing");

        Assert.Null(family);
    }

    [Fact]
    public async Task ListPlans_FiltersArchivedProducts()
    {
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson("""
            [
              {"product":{"id":10,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","archived_at":null}},
              {"product":{"id":11,"handle":"old-plan","name":"Old","archived_at":"2026-01-01T00:00:00+00:00"}}
            ]
            """);
        var client = CreateClient(handler, DefaultOptions());

        var plans = await client.ListPlansAsync(1);

        Assert.Single(plans);
        Assert.Equal("eshop-pro", plans[0].Handle);
        Assert.Equal(29900, plans[0].PriceInCents);
    }

    [Fact]
    public async Task FindCustomerByReference_ReturnsCustomerWhenFound()
    {
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson("""{"customer":{"id":42,"reference":"eshop-user-demouser@microsoft.com","email":"demouser@microsoft.com"}}""");
        var client = CreateClient(handler, DefaultOptions());

        var customer = await client.FindCustomerByReferenceAsync("eshop-user-demouser@microsoft.com");

        Assert.NotNull(customer);
        Assert.Equal(42, customer!.Id);
        Assert.Contains("customers/lookup.json?reference=eshop-user-demouser%40microsoft.com",
            handler.Requests[0].RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindCustomerByReference_ReturnsNullOn404()
    {
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueStatus(HttpStatusCode.NotFound);
        var client = CreateClient(handler, DefaultOptions());

        var customer = await client.FindCustomerByReferenceAsync("missing-reference");

        Assert.Null(customer);
    }

    [Fact]
    public async Task CreateCustomer_SendsEnvelopeAndParsesResponse()
    {
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson("""{"customer":{"id":7,"reference":"ref-1","email":"a@b.c"}}""", HttpStatusCode.Created);
        var client = CreateClient(handler, DefaultOptions());

        var created = await client.CreateCustomerAsync(new MaxioCustomerRequest
        {
            Reference = "ref-1",
            Email = "a@b.c",
            FirstName = "Demo",
            LastName = "eShopOnWeb"
        });

        Assert.Equal(7, created.Id);
        var body = handler.RequestBodies[0];
        Assert.Contains("\"customer\"", body, StringComparison.Ordinal);
        Assert.Contains("\"reference\":\"ref-1\"", body.Replace(" ", ""), StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.EndsWith("customers.json", handler.Requests[0].RequestUri!.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateSubscription_SendsExpectedPayloadAndParsesResponse()
    {
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson("""
            {"subscription":{"id":99,"state":"active","currency":"USD","balance_in_cents":29900,
            "next_assessment_at":"2027-01-23T02:49:37+05:00","product":{"id":10,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900}}}
            """, HttpStatusCode.Created);
        var client = CreateClient(handler, DefaultOptions());

        var subscription = await client.CreateSubscriptionAsync(new MaxioSubscriptionRequest
        {
            CustomerId = 42,
            ProductHandle = "eshop-pro",
            Reference = "ref-sub",
            PaymentCollectionMethod = "remittance",
            Metafields = new Dictionary<string, string> { ["eshop_user_id"] = "user-1" }
        });

        Assert.Equal(99, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.Product!.Handle);

        var body = handler.RequestBodies[0].Replace(" ", "");
        Assert.Contains("\"subscription\"", body, StringComparison.Ordinal);
        Assert.Contains("\"customer_id\":42", body, StringComparison.Ordinal);
        Assert.Contains("\"product_handle\":\"eshop-pro\"", body, StringComparison.Ordinal);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", body, StringComparison.Ordinal);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.EndsWith("subscriptions.json", handler.Requests[0].RequestUri!.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateSubscription_ThrowsWithParsedErrorsOn422()
    {
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson("""{"errors":["Product with API Handle 'nope' does not exist for this site."]}""",
            HttpStatusCode.UnprocessableEntity);
        var client = CreateClient(handler, DefaultOptions());

        var exception = await Assert.ThrowsAsync<MaxioApiException>(() => client.CreateSubscriptionAsync(new MaxioSubscriptionRequest
        {
            CustomerId = 42,
            ProductHandle = "nope"
        }));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("does not exist", exception.Errors[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateSubscription_RequiresCustomerAndProduct()
    {
        var handler = new FakeHttpMessageHandler();
        var client = CreateClient(handler, DefaultOptions());

        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateSubscriptionAsync(new MaxioSubscriptionRequest()));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateSubscriptionAsync(new MaxioSubscriptionRequest { CustomerId = 1 }));
    }
}