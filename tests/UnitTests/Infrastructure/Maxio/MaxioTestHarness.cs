using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Builds the service under test against the SDK's HttpClient seam: a stub handler with a
/// scripted call sequence (no real network), the SDK client with placeholder credentials
/// (every credential the operations under test require is set, even against the stub), and
/// a fresh in-memory CatalogContext as the app-owned claim store.
/// </summary>
internal static class MaxioTestHarness
{
    public const string UserName = "demouser@microsoft.com";
    public const string PlanHandle = "eshop-pro";

    public static (MaxioSubscriptionService Service, CatalogContext Db) Create(StubHandler handler, string? databaseName = null)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" }
        });

        var dbName = databaseName ?? "maxio-test-" + Guid.NewGuid();
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(dbName).Options;
        var db = new CatalogContext(options);

        var service = new MaxioSubscriptionService(
            client,
            db,
            Options.Create(new MaxioOptions
            {
                ApiKey = "test-api-key",
                Subdomain = "test-site",
                ProductFamilyHandle = "test-family"
            }),
            NullLogger<MaxioSubscriptionService>.Instance);

        return (service, db);
    }

    public static string DbName() => "maxio-test-" + Guid.NewGuid();
}

/// <summary>
/// One scripted reply: a status + JSON body, or a transport failure (the stub throws, which
/// the SDK surfaces as SdkConnectionException).
/// </summary>
internal sealed class StubReply
{
    public HttpStatusCode? Status { get; init; }
    public string Json { get; init; } = "";
    public Exception? Failure { get; init; }

    public static StubReply Ok(string json) => new() { Status = HttpStatusCode.OK, Json = json };
    public static StubReply Created(string json) => new() { Status = HttpStatusCode.Created, Json = json };
    public static StubReply Status404() => new() { Status = HttpStatusCode.NotFound };
    public static StubReply Unprocessable(string json) => new() { Status = HttpStatusCode.UnprocessableEntity, Json = json };
    public static StubReply ConnectionFailure() => new() { Failure = new HttpRequestException("connection reset (scripted)") };
}

/// <summary>
/// Responds from a queue of scripted replies, in call order. An unscripted extra request
/// fails the test loudly — the queue asserts the exact call sequence the service makes.
/// </summary>
internal sealed class ScriptedResponder
{
    private readonly Queue<StubReply> _queue = new();

    public ScriptedResponder(params StubReply[] replies)
    {
        foreach (var reply in replies)
        {
            _queue.Enqueue(reply);
        }
    }

    public void Enqueue(params StubReply[] replies)
    {
        foreach (var reply in replies)
        {
            _queue.Enqueue(reply);
        }
    }

    public int Remaining => _queue.Count;

    public HttpResponseMessage Respond(HttpRequestMessage request)
    {
        if (_queue.Count == 0)
        {
            throw new InvalidOperationException(
                $"Unexpected extra request to the Maxio stub: {request.Method} {request.RequestUri?.PathAndQuery}");
        }

        var reply = _queue.Dequeue();
        if (reply.Failure is not null)
        {
            throw reply.Failure;
        }

        var response = new HttpResponseMessage(reply.Status!.Value);
        if (!string.IsNullOrEmpty(reply.Json))
        {
            response.Content = new StringContent(reply.Json, Encoding.UTF8, "application/json");
        }

        return response;
    }
}

/// <summary>Wire-format JSON fixtures — shaped exactly as the SDK models declare (contract sheet §2).</summary>
internal static class MaxioFixtures
{
    public const string OnePlan =
        """
        [{"product":{"handle":"eshop-pro","name":"Pro Plan","description":"The pro plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}}]
        """;

    public const string TwoPlansOneArchived =
        """
        [{"product":{"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}},
         {"product":{"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}},
         {"product":{"handle":"old-plan","name":"Old Plan","price_in_cents":1000,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false,"archived_at":"2026-01-01T00:00:00Z"}}]
        """;

    public const string Customer =
        """
        {"customer":{"id":123,"reference":"eshop-user-x","email":"demouser@microsoft.com","first_name":"Demouser","last_name":"User"}}
        """;

    public const string Subscription =
        """
        {"subscription":{"id":456,"state":"active","reference":"eshop-x-eshop-pro","product_price_in_cents":29900,"current_billing_amount_in_cents":29900,"current_period_started_at":"2026-12-21T00:00:00Z","current_period_ends_at":"2027-01-21T00:00:00Z","activated_at":"2026-12-21T00:00:00Z","product":{"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900}}}
        """;

    public static string TwoSubscriptions() =>
        "[" +
        "{\"subscription\":{\"id\":456,\"state\":\"active\",\"reference\":\"eshop-x-eshop-pro\",\"product_price_in_cents\":29900,\"current_period_ends_at\":\"2027-01-21T00:00:00Z\",\"product\":{\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\"}}}" +
        "," +
        "{\"subscription\":{\"id\":789,\"state\":\"canceled\",\"reference\":\"eshop-x-basic-plan\",\"product_price_in_cents\":2900,\"current_period_ends_at\":\"2027-02-01T00:00:00Z\",\"product\":{\"handle\":\"basic-plan\",\"name\":\"Basic Plan\"}}}" +
        "]";

    public static string ProductsPage(int count, string handlePrefix = "plan")
    {
        var items = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            items.Add("{\"product\":{\"handle\":\"" + handlePrefix + "-" + i +
                      "\",\"name\":\"Plan " + i + "\",\"price_in_cents\":1000,\"interval\":1,\"interval_unit\":\"month\"}}");
        }

        return "[" + string.Join(",", items) + "]";
    }
}