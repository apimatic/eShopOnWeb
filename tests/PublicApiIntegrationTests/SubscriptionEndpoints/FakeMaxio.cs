using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Stands in for Maxio at the HTTP level and remembers what was created.</summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly List<(int Id, string Reference)> _customers = new();
    private readonly List<(int Id, int CustomerId, string Reference, string Plan)> _subscriptions = new();
    private int _nextId = 100;

    public int CustomersCreated => _customers.Count;
    public int SubscriptionsCreated => _subscriptions.Count;
    public int SubscriptionsSent { get; private set; }

    /// <summary>Store the next subscription, then drop the connection instead of answering.</summary>
    public bool DropNextSubscriptionAnswer { get; set; }

    /// <summary>Do not show subscriptions yet, as if they were still being processed.</summary>
    public bool HideSubscriptions { get; set; }

    public void Reset()
    {
        _customers.Clear();
        _subscriptions.Clear();
        SubscriptionsSent = 0;
        DropNextSubscriptionAnswer = HideSubscriptions = false;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
        await Task.Delay(20, cancellationToken);
        lock (_lock)
        {
            var response = Respond(request, JsonDocument.Parse(body).RootElement);
            response.RequestMessage = request;
            return response;
        }
    }

    private HttpResponseMessage Respond(HttpRequestMessage request, JsonElement body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];
        switch ($"{request.Method} {path}")
        {
            case "GET /product_families/handle%3Atest-family/products.json":
                return Json(HttpStatusCode.OK, new[] { new { product = Product("gold") }, new { product = Product("silver") } });

            case "GET /customers/lookup.json":
                var customer = _customers.Find(candidate => candidate.Reference == reference);
                return customer.Id == 0 ? NotFound() : Json(HttpStatusCode.OK, new { customer = new { id = customer.Id, reference } });

            case "POST /customers.json":
                reference = body.GetProperty("customer").GetProperty("reference").GetString()!;
                _customers.Add((_nextId++, reference));
                return Json(HttpStatusCode.Created, new { customer = new { id = _customers[^1].Id, reference } });

            case "GET /subscriptions/lookup.json":
                var found = _subscriptions.Find(candidate => candidate.Reference == reference);
                return found.Id == 0 || HideSubscriptions ? NotFound() : Json(HttpStatusCode.OK, Envelope(found));

            case "POST /subscriptions.json":
                SubscriptionsSent++;
                var sent = body.GetProperty("subscription");
                _subscriptions.Add((_nextId++, sent.GetProperty("customer_id").GetInt32(),
                    sent.GetProperty("reference").GetString()!, sent.GetProperty("product_handle").GetString()!));
                if (DropNextSubscriptionAnswer)
                {
                    DropNextSubscriptionAnswer = false;
                    throw new HttpRequestException("connection reset");
                }

                return Json(HttpStatusCode.Created, Envelope(_subscriptions[^1]));

            default:
                var owner = int.Parse(path.Split('/')[2]);
                return Json(HttpStatusCode.OK, _subscriptions
                    .Where(subscription => subscription.CustomerId == owner && !HideSubscriptions).Select(Envelope));
        }
    }

    private static object Product(string handle) => new
    {
        id = 1, handle, name = handle, price_in_cents = 29900, interval = 1, interval_unit = "month",
        product_family = new { id = 2, handle = "test-family" }
    };

    private static object Envelope((int Id, int CustomerId, string Reference, string Plan) subscription) => new
    {
        subscription = new
        {
            id = subscription.Id, reference = subscription.Reference, state = "active", currency = "USD",
            product_price_in_cents = 29900, next_assessment_at = "2027-01-31T12:00:00Z",
            customer = new { id = subscription.CustomerId }, product = Product(subscription.Plan)
        }
    };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound) { Content = new StringContent("") };

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
