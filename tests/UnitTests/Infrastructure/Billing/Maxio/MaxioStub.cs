using System.Collections.Concurrent;
using System.Net;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

/// <summary>
/// An in-memory stand-in for the Maxio HTTP API behind a real SDK client: tests set a responder per
/// route and assert on the requests the SDK actually sent.
/// </summary>
internal sealed class MaxioStub : HttpMessageHandler
{
    public const string BaseUrl = "https://maxio.stub.invalid";

    private readonly ConcurrentQueue<(HttpMethod Method, string Path, string? Body)> _requests = new();

    public Func<HttpRequestMessage, string?, HttpResponseMessage>? Responder { get; set; }

    public IReadOnlyList<(HttpMethod Method, string Path, string? Body)> Requests => _requests.ToList();

    public int Count(HttpMethod method, string pathSuffix) =>
        Requests.Count(r => r.Method == method && r.Path.EndsWith(pathSuffix, StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Read the body now: the SDK disposes request content after each attempt.
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        _requests.Enqueue((request.Method, request.RequestUri!.AbsolutePath, body));
        var response = Responder?.Invoke(request, body) ?? Json(HttpStatusCode.NotFound, "{}");
        response.RequestMessage = request;
        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public MaxioSubscriptionBillingService CreateService(Converge? converge = null, MaxioSettings? settings = null)
    {
        settings ??= new MaxioSettings
        {
            ApiKey = "test-key",
            BaseUrl = BaseUrl,
            ProductFamilyHandle = "test-family",
            ReadBudget = TimeSpan.FromSeconds(10),
            WriteBudget = TimeSpan.FromSeconds(10),
        };

        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
            Timeout = TimeSpan.FromSeconds(5),
        };
        options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
        options.Logging = options.Logging with { LoggerFactory = NullLoggerFactory.Instance };

        var client = new MaxioAdvancedBillingClient(new HttpClient(this), options);
        return new MaxioSubscriptionBillingService(client, converge ?? new Converge(), Options.Create(settings),
            NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    // ------------------------------------------------------------ canned bodies

    public static string Product(string handle, long priceInCents = 29900, bool requireCard = false, bool archived = false) =>
        $$$"""{"product":{"id":{{{Math.Abs(handle.GetHashCode()) % 100000}}},"handle":"{{{handle}}}","name":"{{{handle}}} name","price_in_cents":{{{priceInCents}}},"interval":1,"interval_unit":"month","require_credit_card":{{{(requireCard ? "true" : "false")}}}{{{(archived ? ",\"archived_at\":\"2024-01-01T00:00:00Z\"" : "")}}}}}""";

    public static string Customer(int id, string reference) =>
        $$$"""{"customer":{"id":{{{id}}},"reference":"{{{reference}}}","email":"shopper@example.com"}}""";

    public static string Subscription(int id, string productHandle, string state = "active") =>
        $$$"""{"subscription":{"id":{{{id}}},"state":"{{{state}}}","product_price_in_cents":29900,"currency":"USD","current_period_ends_at":"2027-01-12T10:00:00-05:00","created_at":"2026-12-12T10:00:00-05:00","product":{"handle":"{{{productHandle}}}","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"} } }""";

    public const string RelationshipInvoicingSite = """{"site":{"id":1,"relationship_invoicing_enabled":true}}""";
}
