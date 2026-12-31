using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

// Exercise the plugin SDK's real serialization, response handling and retry policy without network access.
internal sealed class BillingStub : HttpMessageHandler
{
    public int CustomerWrites;
    public int SubscriptionWrites;
    public int CatalogReads;
    public string? DropResponseFor { get; set; }
    public HttpStatusCode? RejectSubscription { get; set; }
    public bool MalformedCatalog { get; set; }
    public bool FullPages { get; set; }
    public bool RetryRead { get; set; }
    public string State { get; set; } = "active";
    public string? Email { get; private set; }
    public string? Reference { get; private set; }
    private bool _enrolled;

    private static object Product(string handle, string family = "memberships", bool archived = false) => new
    {
        name = "Monthly", handle, price_in_cents = 1234, interval = 1, interval_unit = "month",
        product_family = new { handle = family }, archived_at = archived ? "2023-01-01T00:00:00Z" : null
    };

    private object Customer => new { id = 41, reference = Reference };
    private object Subscription => new
    {
        subscription = new
        {
            id = 73, customer = Customer, product = Product("monthly"), state = State,
            next_assessment_at = "2027-02-01T00:00:00Z", currency = "USD"
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        var auth = request.Headers.Authorization;
        if (uri.Host != "billing.invalid" || auth?.Scheme != "Basic" ||
            auth.Parameter != Convert.ToBase64String(Encoding.UTF8.GetBytes("unused-test-key:x")))
            return new(HttpStatusCode.Unauthorized);

        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (request.Method == HttpMethod.Get)
        {
            switch (path)
            {
                case "/stub/product_families/handle:memberships/products.json":
                    if (Interlocked.Increment(ref CatalogReads) == 1 && RetryRead)
                        return new(HttpStatusCode.ServiceUnavailable);
                    if (MalformedCatalog)
                        return Json(new[] { new { invalid = "private provider response" } });
                    if (FullPages)
                        return Json(Enumerable.Repeat(new { product = Product("monthly") }, 200));
                    return Json(new[]
                    {
                        new { product = Product("monthly") },
                        new { product = Product("foreign", "other") },
                        new { product = Product("old", archived: true) }
                    });
                case "/stub/customers/lookup.json":
                    return Reference != null && query["reference"] == Reference
                        ? Json(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case "/stub/customers/41/subscriptions.json":
                    return Json(_enrolled ? new[] { Subscription } : Array.Empty<object>());
            }
        }

        if (request.Method != HttpMethod.Post)
            throw new InvalidOperationException("Unexpected billing method.");

        var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
        if (path == "/stub/customers.json")
        {
            Interlocked.Increment(ref CustomerWrites);
            await Task.Delay(60, ct);
            var data = body.GetProperty("customer");
            Email = data.GetProperty("email").GetString();
            Reference = data.GetProperty("reference").GetString();
            if (DropResponseFor == "customer")
                throw new HttpRequestException("Lost customer response");
            return Json(new { customer = Customer });
        }
        if (path == "/stub/subscriptions.json")
        {
            Interlocked.Increment(ref SubscriptionWrites);
            var data = body.GetProperty("subscription");
            if (data.GetProperty("customer_id").GetInt32() != 41 ||
                data.GetProperty("product_handle").GetString() != "monthly" ||
                string.IsNullOrWhiteSpace(data.GetProperty("reference").GetString()))
                throw new InvalidOperationException("Wrong enrollment.");
            if (RejectSubscription is { } status)
                return Json(new { errors = new[] { "private provider response" } }, status);
            await Task.Delay(60, ct);
            _enrolled = true;
            if (DropResponseFor == "subscription")
                throw new HttpRequestException("Lost subscription response");
            return Json(Subscription);
        }

        throw new InvalidOperationException("Unexpected billing path.");
    }

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value) };
}
