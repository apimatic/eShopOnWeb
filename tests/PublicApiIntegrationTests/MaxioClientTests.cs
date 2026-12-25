using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioClientTests
{
    // These values are deliberately fictional; the handler never makes a network request.
    private const string ApiKey = "test-only-key";
    private const string BaseUrl = "https://billing.example.test/api/";
    private const long CustomerId = 12345;
    private const string ProductHandle = "premium / plus";
    private const string Reference = "enrollment-ref-123";

    [TestMethod]
    [DataRow(true, "remittance")]
    [DataRow(false, "invoice")]
    public async Task CreateSubscriptionUsesSiteCollectionMethodAndReturnsSubscriptionPrice(bool relationshipInvoicing, string expectedMethod)
    {
        using var handler = new ScriptedHandler(
            () => JsonResponse($"{{\"site\":{{\"id\":42,\"currency\":\"USD\",\"relationship_invoicing_enabled\":{relationshipInvoicing.ToString().ToLowerInvariant()}}}}}"),
            () => JsonResponse("""
                {"subscription":{
                    "id":67890,"customer":{"id":12345},"reference":"enrollment-ref-123",
                    "state":"active","product_price_in_cents":1357,"currency":"USD","receives_invoice_emails":false,
                    "current_period_ends_at":"2027-01-01T00:00:00Z",
                    "next_assessment_at":"2027-01-02T00:00:00Z",
                    "product":{"handle":"premium / plus","name":"Premium Plus","price_in_cents":9999,
                               "interval":1,"interval_unit":"month"}
                }}
                """, HttpStatusCode.Created));
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        var site = await client.GetSiteAsync(CancellationToken.None);
        Assert.AreEqual(42L, site.Id);
        Assert.AreEqual(relationshipInvoicing, site.RelationshipInvoicingEnabled);
        Assert.AreEqual("USD", site.Currency);
        var result = await client.CreateSubscriptionAsync(CustomerId, ProductHandle, Reference, site, CancellationToken.None);

        Assert.AreEqual(2, handler.Requests.Count);
        AssertRequest(handler.Requests[0], HttpMethod.Get, BaseUrl + "site.json");
        AssertRequest(handler.Requests[1], HttpMethod.Post, BaseUrl + "subscriptions.json");
        AssertSubscriptionBody(handler.Requests[1], expectedMethod);
        Assert.AreEqual(67890L, result.Id);
        Assert.AreEqual(CustomerId, result.CustomerId);
        Assert.AreEqual(Reference, result.Reference);
        Assert.AreEqual("active", result.State);
        Assert.AreEqual(ProductHandle, result.PlanHandle);
        Assert.AreEqual("Premium Plus", result.PlanName);
        Assert.AreEqual(1357L, result.ProductPriceInCents);
        Assert.AreEqual("USD", result.Currency);
        Assert.AreEqual(false, result.ReceivesInvoiceEmails);
        Assert.AreEqual(1, result.Interval);
        Assert.AreEqual("month", result.IntervalUnit);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-01T00:00:00Z"), result.NextBillingDate);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-02T00:00:00Z"), result.NextAssessmentAt);
    }

    [TestMethod]
    [DataRow("{\"site\":{\"id\":42}}")]
    [DataRow("{\"site\":{\"id\":42,\"relationship_invoicing_enabled\":null}}")]
    [DataRow("{\"site\":{\"id\":42,\"relationship_invoicing_enabled\":\"true\"}}")]
    [DataRow("{\"site\":{\"id\":42,\"relationship_invoicing_enabled\":1}}")]
    [DataRow("{\"site\":{\"id\":42,\"relationship_invoicing_enabled\":true,\"relationship_invoicing_enabled\":false}}")]
    [DataRow("{\"site\":{\"relationship_invoicing_enabled\":true}}")]
    [DataRow("{\"site\":{\"id\":0,\"relationship_invoicing_enabled\":true}}")]
    [DataRow("{\"site\":{\"id\":42,\"relationship_invoicing_enabled\":true,\"currency\":123}}")]
    [DataRow("{}")]
    [DataRow("{\"site\":")]
    public async Task InvalidSiteResponseNeverPostsSubscription(string siteResponse)
    {
        using var handler = new ScriptedHandler(() => JsonResponse(siteResponse));
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        await Assert.ThrowsExceptionAsync<MaxioException>(async () =>
        {
            var site = await client.GetSiteAsync(CancellationToken.None);
            await client.CreateSubscriptionAsync(CustomerId, ProductHandle, Reference, site, CancellationToken.None);
        });

        Assert.AreEqual(1, handler.Requests.Count);
        AssertRequest(handler.Requests[0], HttpMethod.Get, BaseUrl + "site.json");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedSubscriptionPostIsNotRetried(bool networkFailure)
    {
        using var handler = new ScriptedHandler(
            () => JsonResponse("{\"site\":{\"id\":42,\"relationship_invoicing_enabled\":true}}"),
            () => networkFailure
                ? throw new HttpRequestException("simulated network failure")
                : JsonResponse("{\"errors\":[\"invalid\"]}", HttpStatusCode.UnprocessableEntity));
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        var site = await client.GetSiteAsync(CancellationToken.None);
        var error = await Assert.ThrowsExceptionAsync<MaxioException>(async () =>
            await client.CreateSubscriptionAsync(CustomerId, ProductHandle, Reference, site, CancellationToken.None));

        Assert.AreEqual(networkFailure ? null : HttpStatusCode.UnprocessableEntity, error.StatusCode);
        Assert.AreEqual(2, handler.Requests.Count);
        AssertRequest(handler.Requests[0], HttpMethod.Get, BaseUrl + "site.json");
        AssertRequest(handler.Requests[1], HttpMethod.Post, BaseUrl + "subscriptions.json");
        AssertSubscriptionBody(handler.Requests[1], "remittance");
    }

    [TestMethod]
    public async Task GetPlansEncodesFamilyPaginatesUntilEmptyAndExcludesArchived()
    {
        using var handler = new ScriptedHandler(
            () => JsonResponse("{\"site\":{\"id\":42,\"relationship_invoicing_enabled\":false,\"currency\":\"CAD\"}}"),
            () => JsonResponse("""
                [
                  {"product":{"id":1,"handle":"basic","name":"Basic","description":"First plan",
                              "price_in_cents":2100,"initial_charge_in_cents":500,"trial_price_in_cents":200,
                              "trial_interval":14,"trial_interval_unit":"day","taxable":true,
                              "interval":1,"interval_unit":"month","archived_at":null}},
                  {"product":{"id":2,"handle":"old","name":"Old","archived_at":"2026-01-01T00:00:00Z"}},
                  {"product":{"id":3,"handle":null,"name":"No handle","archived_at":null}}
                ]
                """),
            () => JsonResponse("""
                [{"product":{"id":4,"handle":"annual","name":"Annual","price_in_cents":19000,
                             "interval":12,"interval_unit":"month","archived_at":null}}]
                """),
            () => JsonResponse("[]"));
        using var http = new HttpClient(handler);
        var client = CreateClient(http, "family /+?");

        var plans = await client.GetPlansAsync(CancellationToken.None);

        Assert.AreEqual(4, handler.Requests.Count);
        AssertRequest(handler.Requests[0], HttpMethod.Get, BaseUrl + "site.json");
        for (int i = 1; i < handler.Requests.Count; i++)
        {
            AssertRequest(handler.Requests[i], HttpMethod.Get,
                BaseUrl + "product_families/handle:family%20%2F%2B%3F/products.json?include_archived=false&per_page=200&page=" + i);
        }
        Assert.AreEqual(2, plans.Count);
        Assert.AreEqual(1L, plans[0].Id);
        Assert.AreEqual("basic", plans[0].Handle);
        Assert.AreEqual("Basic", plans[0].Name);
        Assert.AreEqual("First plan", plans[0].Description);
        Assert.AreEqual(2100L, plans[0].PriceInCents);
        Assert.AreEqual(500L, plans[0].InitialChargeInCents);
        Assert.AreEqual(200L, plans[0].TrialPriceInCents);
        Assert.AreEqual(14, plans[0].TrialInterval);
        Assert.AreEqual("day", plans[0].TrialIntervalUnit);
        Assert.AreEqual(true, plans[0].Taxable);
        Assert.AreEqual("CAD", plans[0].Currency);
        Assert.AreEqual(1, plans[0].Interval);
        Assert.AreEqual("month", plans[0].IntervalUnit);
        Assert.AreEqual(4L, plans[1].Id);
        Assert.AreEqual("annual", plans[1].Handle);
        Assert.AreEqual("Annual", plans[1].Name);
        Assert.AreEqual(19000L, plans[1].PriceInCents);
        Assert.IsNull(plans[1].InitialChargeInCents);
        Assert.IsNull(plans[1].TrialPriceInCents);
        Assert.IsNull(plans[1].TrialInterval);
        Assert.IsNull(plans[1].TrialIntervalUnit);
        Assert.IsNull(plans[1].Taxable);
        Assert.AreEqual("CAD", plans[1].Currency);
        Assert.AreEqual(12, plans[1].Interval);
        Assert.AreEqual("month", plans[1].IntervalUnit);
    }

    [TestMethod]
    public async Task FindCustomerSearchesEveryPageForAnExactCaseSensitiveReference()
    {
        const string reference = "cust+alpha /1";
        using var handler = new ScriptedHandler(
            () => JsonResponse("""
                [
                  {"customer":{"id":1,"reference":"cust+alpha /10"}},
                  {"customer":{"id":2,"reference":"CUST+alpha /1"}}
                ]
                """),
            () => JsonResponse("""
                [{"customer":{"id":12345,"reference":"cust+alpha /1","email":"customer@example.test",
                              "first_name":"Ada","last_name":"Example"}}]
                """),
            () => JsonResponse("[]"));
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        var customer = await client.FindCustomerByReferenceAsync(reference, CancellationToken.None);

        Assert.IsNotNull(customer);
        Assert.AreEqual(CustomerId, customer.Id);
        Assert.AreEqual(reference, customer.Reference);
        Assert.AreEqual("customer@example.test", customer.Email);
        Assert.AreEqual("Ada", customer.FirstName);
        Assert.AreEqual("Example", customer.LastName);
        Assert.AreEqual(3, handler.Requests.Count);
        for (int i = 0; i < handler.Requests.Count; i++)
        {
            AssertRequest(handler.Requests[i], HttpMethod.Get,
                BaseUrl + "customers.json?q=cust%2Balpha%20%2F1&per_page=200&page=" + (i + 1));
        }
    }

    [TestMethod]
    public async Task FindCustomerReturnsNullWhenOnlySimilarReferencesExist()
    {
        using var handler = new ScriptedHandler(
            () => JsonResponse("""
                [{"customer":{"id":1,"reference":"enrollment-ref-1234"}},
                 {"customer":{"id":2,"reference":"Enrollment-ref-123"}}]
                """),
            () => JsonResponse("[]"));
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        var customer = await client.FindCustomerByReferenceAsync(Reference, CancellationToken.None);

        Assert.IsNull(customer);
        Assert.AreEqual(2, handler.Requests.Count);
        for (int i = 0; i < handler.Requests.Count; i++)
        {
            AssertRequest(handler.Requests[i], HttpMethod.Get,
                BaseUrl + "customers.json?q=enrollment-ref-123&per_page=200&page=" + (i + 1));
        }
    }

    [TestMethod]
    public async Task FindCustomerRejectsDuplicateExactReferencesAcrossPages()
    {
        using var handler = new ScriptedHandler(
            () => JsonResponse("""
                [{"customer":{"id":1,"reference":"enrollment-ref-123"}},
                 {"customer":{"id":2,"reference":"enrollment-ref-1234"}}]
                """),
            () => JsonResponse("""
                [{"customer":{"id":3,"reference":"enrollment-ref-123"}}]
                """));
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        await Assert.ThrowsExceptionAsync<MaxioException>(async () =>
            await client.FindCustomerByReferenceAsync(Reference, CancellationToken.None));

        Assert.AreEqual(2, handler.Requests.Count);
        for (int i = 0; i < handler.Requests.Count; i++)
        {
            AssertRequest(handler.Requests[i], HttpMethod.Get,
                BaseUrl + "customers.json?q=enrollment-ref-123&per_page=200&page=" + (i + 1));
        }
    }

    [TestMethod]
    public async Task GetCustomerSubscriptionsRejectsAnotherCustomersSubscriptionOnLaterPage()
    {
        using var handler = new ScriptedHandler(
            () => JsonResponse("""
                [{"subscription":{"id":100,"customer":{"id":12345},"state":"active"}}]
                """),
            () => JsonResponse("""
                [{"subscription":{"id":101,"customer":{"id":54321},"state":"active"}}]
                """));
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        await Assert.ThrowsExceptionAsync<MaxioException>(async () =>
            await client.GetCustomerSubscriptionsAsync(CustomerId, CancellationToken.None));

        Assert.AreEqual(2, handler.Requests.Count);
        for (int i = 0; i < handler.Requests.Count; i++)
        {
            AssertRequest(handler.Requests[i], HttpMethod.Get,
                BaseUrl + "subscriptions.json?customer_id=12345&per_page=200&page=" + (i + 1));
        }
    }

    private static MaxioClient CreateClient(HttpClient http, string family = "test-family") =>
        new(http, Options.Create(new MaxioOptions
        {
            BaseUrl = BaseUrl,
            ApiKey = ApiKey,
            ProductFamilyHandle = family
        }));

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static void AssertRequest(RecordedRequest request, HttpMethod method, string uri)
    {
        Assert.AreEqual(method, request.Method);
        Assert.AreEqual(uri, request.Uri);
        Assert.AreEqual("Basic", request.AuthorizationScheme);
        Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes(ApiKey + ":x")), request.AuthorizationParameter);
        Assert.AreEqual("application/json", request.Accept);
    }

    private static void AssertSubscriptionBody(RecordedRequest request, string expectedMethod)
    {
        Assert.AreEqual("application/json", request.ContentType);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.AreEqual(1, body.RootElement.EnumerateObject().Count());
        var subscription = body.RootElement.GetProperty("subscription");
        Assert.AreEqual(5, subscription.EnumerateObject().Count());
        Assert.AreEqual(CustomerId, subscription.GetProperty("customer_id").GetInt64());
        Assert.AreEqual(ProductHandle, subscription.GetProperty("product_handle").GetString());
        Assert.AreEqual(Reference, subscription.GetProperty("reference").GetString());
        Assert.AreEqual(expectedMethod, subscription.GetProperty("payment_collection_method").GetString());
        Assert.AreEqual("false", subscription.GetProperty("receives_invoice_emails").GetString());
    }

    private sealed record RecordedRequest(HttpMethod Method, string Uri, string? AuthorizationScheme,
        string? AuthorizationParameter, string Accept, string? ContentType, string? Body);

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses;
        public List<RecordedRequest> Requests { get; } = new();

        public ScriptedHandler(params Func<HttpResponseMessage>[] responses) => _responses = new(responses);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization?.Scheme, request.Headers.Authorization?.Parameter,
                request.Headers.Accept.ToString(), request.Content?.Headers.ContentType?.MediaType,
                request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (_responses.Count == 0) throw new AssertFailedException("Unexpected extra HTTP request.");
            return _responses.Dequeue()();
        }
    }
}
