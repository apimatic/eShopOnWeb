using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Stands in for Maxio below the real SDK client. Like Maxio, it allows one customer per reference
/// but any number of subscriptions with the same one, so a duplicate would show.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _customers = new();
    private int _lastId = 1000;

    public record StoredSubscription(int Id, int CustomerId, string Reference, string PlanHandle)
    {
        public string State { get; set; } = "active";
    }

    public List<StoredSubscription> Subscriptions { get; } = new();
    public List<(string Method, string Path, string? Body, string? Authorization)> Requests { get; } = new();

    /// <summary>Runs before a request takes effect; a non-null answer replaces it.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Before { get; set; }

    /// <summary>Runs after a request took effect; may throw to lose the answer.</summary>
    public Action<HttpRequestMessage>? After { get; set; }

    public int CustomersCreated => _customers.Count;
    public int Posts(string path) { lock (_lock) { return Requests.Count(r => r.Method == "POST" && r.Path == path); } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_lock)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body, request.Headers.Authorization?.ToString()));
        }

        // Long enough for concurrent requests to overlap.
        await Task.Delay(20, cancellationToken);

        var response = Before?.Invoke(request);
        if (response is null)
        {
            lock (_lock)
            {
                response = Answer(request, body);
            }
            After?.Invoke(request);
        }

        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Answer(HttpRequestMessage request, string? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var reference = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];

        switch (request.Method.Method, path)
        {
            case ("GET", "/product_families/handle%3Atest-family/products.json"):
                return Json(HttpStatusCode.OK, new[] { Product("gold", 4999), Product("silver", 1950) });

            case ("GET", "/site.json"):
                return Json(HttpStatusCode.OK, new { site = new { currency = "USD", relationship_invoicing_enabled = true, test = true } });

            case ("GET", "/customers/lookup.json"):
                return _customers.TryGetValue(reference!, out var id)
                    ? Json(HttpStatusCode.OK, new { customer = new { id, reference } })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);

            case ("POST", "/customers.json"):
                var customerReference = Read(body, "customer").GetProperty("reference").GetString()!;
                return _customers.TryAdd(customerReference, ++_lastId)
                    ? Json(HttpStatusCode.Created, new { customer = new { id = _lastId, reference = customerReference } })
                    : Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference: must be unique - that value has been taken." } });

            case ("GET", "/subscriptions/lookup.json"):
                var found = Subscriptions.FirstOrDefault(s => s.Reference == reference);
                return found is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, Envelope(found));

            case ("POST", "/subscriptions.json"):
                var sent = Read(body, "subscription");
                var created = new StoredSubscription(++_lastId, sent.GetProperty("customer_id").GetInt32(),
                    sent.GetProperty("reference").GetString()!, sent.GetProperty("product_handle").GetString()!);
                Subscriptions.Add(created);
                return Json(HttpStatusCode.Created, Envelope(created));

            case ("GET", _) when path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"):
                var customerId = int.Parse(path.Split('/')[2]);
                return Json(HttpStatusCode.OK, Subscriptions.Where(s => s.CustomerId == customerId).Select(Envelope).ToArray());

            default:
                return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        }
    }

    private static object Product(string handle, int cents) => new { product = Plan(handle, cents) };

    private static object Plan(string handle, int cents) =>
        new { id = cents, handle, name = $"{handle} plan", price_in_cents = cents, interval = 1, interval_unit = "month" };

    private static object Envelope(StoredSubscription s) => new
    {
        subscription = new
        {
            id = s.Id,
            state = s.State,
            reference = s.Reference,
            currency = "USD",
            product_price_in_cents = s.PlanHandle == "gold" ? 4999 : 1950,
            next_assessment_at = "2030-02-01T00:00:00Z",
            customer = new { id = s.CustomerId },
            product = Plan(s.PlanHandle, s.PlanHandle == "gold" ? 4999 : 1950)
        }
    };

    private static JsonElement Read(string? body, string property) => JsonDocument.Parse(body!).RootElement.GetProperty(property);

    public static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
