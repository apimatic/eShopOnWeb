using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A fake Maxio: answers by "METHOD path" and records every request (with its body, captured while readable).
/// </summary>
public sealed class MaxioStub : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<Func<HttpRequestMessage, HttpResponseMessage>>> _routes = new();

    public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = new();

    /// <summary>Queue a responder for "METHOD /path". The last responder for a route repeats.</summary>
    public MaxioStub On(string route, Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        if (!_routes.TryGetValue(route, out var queue))
            _routes[route] = queue = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>();
        queue.Enqueue(responder);
        return this;
    }

    public MaxioStub On(string route, HttpStatusCode status, string json) => On(route, _ => Json(status, json));

    public int Count(string method, string path) =>
        Requests.Count(r => r.Method.Method == method && PathOf(r.Uri) == path);

    public static string PathOf(Uri uri) => Uri.UnescapeDataString(uri.AbsolutePath);

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Func<HttpRequestMessage, HttpResponseMessage> responder;
        lock (_gate)
        {
            Requests.Add((request.Method, request.RequestUri!, body));
            var route = $"{request.Method.Method} {PathOf(request.RequestUri!)}";
            if (!_routes.TryGetValue(route, out var queue) || queue.Count == 0)
                return Json(HttpStatusCode.NotImplemented, $"{{\"errors\":[\"no stub for {route}\"]}}");
            responder = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
        }

        var response = responder(request);
        response.RequestMessage = request;
        return response;
    }

    // ---------------------------------------------------------------- canned Maxio bodies (wire names)

    public const string FamilyPath = "/product_families/handle:test-family/products.json";
    public const string LookupPath = "/customers/lookup.json";
    public const string CustomersPath = "/customers.json";
    public const string SubscriptionsPath = "/subscriptions.json";

    public static string CustomerSubscriptionsPath(int customerId) => $"/customers/{customerId}/subscriptions.json";
    public static string SubscriptionPath(int id) => $"/subscriptions/{id}.json";

    public static string Products(params string[] handles) =>
        "[" + string.Join(",", handles.Select((h, i) =>
            $"{{\"product\":{{\"id\":{i + 1},\"handle\":\"{h}\",\"name\":\"{h} name\",\"price_in_cents\":{(i + 1) * 1000},\"interval\":1,\"interval_unit\":\"month\"}}}}")) + "]";

    public static string Customer(int id, string reference) =>
        $"{{\"customer\":{{\"id\":{id},\"reference\":\"{reference}\",\"first_name\":\"a\",\"last_name\":\"b\",\"email\":\"{reference}\"}}}}";

    public static string SubscriptionBody(int id, string state, string handle, int customerId = 10) =>
        $"{{\"id\":{id},\"state\":\"{state}\",\"product_price_in_cents\":29900,\"currency\":\"USD\"," +
        $"\"next_assessment_at\":\"2027-01-30T10:00:00-05:00\",\"current_period_ends_at\":\"2027-01-30T10:00:00-05:00\"," +
        $"\"product\":{{\"id\":1,\"handle\":\"{handle}\",\"name\":\"{handle} name\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}," +
        $"\"customer\":{{\"id\":{customerId},\"reference\":\"x\"}}}}";

    public static string Subscription(int id, string state, string handle) => $"{{\"subscription\":{SubscriptionBody(id, state, handle)}}}";

    public static string SubscriptionList(params (int Id, string State, string Handle)[] subscriptions) =>
        "[" + string.Join(",", subscriptions.Select(s => Subscription(s.Id, s.State, s.Handle))) + "]";

    // ---------------------------------------------------------------- service under test

    public static MaxioSettings Settings(string? baseUrl = "https://maxio.test") => new()
    {
        ApiKey = "test-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family",
        BaseUrl = baseUrl,
        RequestBudget = TimeSpan.FromSeconds(10),
        ReconciliationBudget = TimeSpan.FromSeconds(5),
    };

    public MaxioSubscriptionBillingService CreateService(MaxioSettings? settings = null)
    {
        settings ??= Settings();
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
            Timeout = TimeSpan.FromSeconds(5),
            Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions { LoggerFactory = NullLoggerFactory.Instance },
        };
        options.Server.Production.Us.Site = settings.Subdomain!;
        if (settings.BaseUrl is not null)
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;

        var client = new MaxioAdvancedBillingClient(new HttpClient(this) { Timeout = Timeout.InfiniteTimeSpan }, options);
        return new MaxioSubscriptionBillingService(client, Options.Create(settings), new KeyedTurns(),
            new FixedDirectory(), NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private sealed class FixedDirectory : IBillingCustomerDirectory
    {
        public Task<BillingCustomerProfile> GetProfileAsync(string userName) =>
            Task.FromResult(new BillingCustomerProfile("demo", "(eShopOnWeb)", userName));
    }
}
