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
/// Stands in for Maxio underneath the SDK's HttpClient, so tests exercise the real SDK with no network.
/// Keeps customers and subscriptions, and can be told to fail particular calls.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customers = new();
    private readonly List<FakeSubscription> _subscriptions = new();
    private int _nextId = 1000;

    public List<string> Requests { get; } = new();
    public List<Uri> RequestUris { get; } = new();
    public List<string> Bodies { get; } = new();

    /// <summary>Delay applied to writes, to widen race windows.</summary>
    public TimeSpan WriteDelay { get; set; }

    /// <summary>Returns a response (or throws) instead of the normal behaviour; null means carry on.</summary>
    public Func<HttpRequestMessage, FakeMaxio, HttpResponseMessage?>? Override { get; set; }

    public int CustomerCreates => Count("POST /customers.json");
    public int SubscriptionCreates => Count("POST /subscriptions.json");
    public IReadOnlyList<FakeSubscription> Subscriptions { get { lock (_gate) { return _subscriptions.ToList(); } } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add($"{request.Method} {path}");
            RequestUris.Add(request.RequestUri);
            Bodies.Add(body);
        }

        if (request.Method == HttpMethod.Post)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        var response = Override?.Invoke(request, this) ?? Handle(request.Method, request.RequestUri, path, body);
        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Handle(HttpMethod method, Uri uri, string path, string body)
    {
        lock (_gate)
        {
            if (path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, new[]
                {
                    new { product = Product("pro-test", "Pro Plan", 29900) },
                    new { product = Product("basic-test", "Basic Plan", 2900) }
                });
            }

            if (path == "/customers/lookup.json")
            {
                return _customers.TryGetValue(Query(uri, "reference"), out var id)
                    ? Json(HttpStatusCode.OK, new { customer = new { id } })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (method == HttpMethod.Post && path == "/customers.json")
            {
                var (id, reference) = ApplyCustomer(body);
                return id is null
                    ? Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference has already been taken" } })
                    : Json(HttpStatusCode.Created, new { customer = new { id, reference } });
            }

            if (method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = int.Parse(path.Split('/')[2]);
                return Json(HttpStatusCode.OK, _subscriptions
                    .Where(s => s.CustomerId == customerId)
                    .Select(s => new { subscription = s.ToWire() }));
            }

            if (method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return Json(HttpStatusCode.Created, new { subscription = Apply(body).ToWire() });
            }

            if (path == "/subscriptions/lookup.json")
            {
                var found = _subscriptions.FirstOrDefault(s => s.Reference == Query(uri, "reference"));
                return found is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, new { subscription = found.ToWire() });
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }
    }

    /// <summary>Records the customer described by a create request body; the id is null if the reference is taken.</summary>
    public (int? Id, string Reference) ApplyCustomer(string body)
    {
        lock (_gate)
        {
            var reference = JsonDocument.Parse(body).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
            if (_customers.ContainsKey(reference))
            {
                return (null, reference);
            }

            _customers[reference] = ++_nextId;
            return (_customers[reference], reference);
        }
    }

    /// <summary>Records the subscription described by a create request body.</summary>
    public FakeSubscription Apply(string body)
    {
        lock (_gate)
        {
            var input = JsonDocument.Parse(body).RootElement.GetProperty("subscription");
            var subscription = new FakeSubscription
            {
                Id = ++_nextId,
                CustomerId = input.GetProperty("customer_id").GetInt32(),
                ProductHandle = input.GetProperty("product_handle").GetString()!,
                Reference = input.GetProperty("reference").GetString()!
            };
            _subscriptions.Add(subscription);
            return subscription;
        }
    }

    public static HttpResponseMessage Json(HttpStatusCode status, object value) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };

    private int Count(string request)
    {
        lock (_gate)
        {
            return Requests.Count(r => r == request);
        }
    }

    private static string Query(Uri uri, string key)
        => uri.Query.TrimStart('?').Split('&')
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair[0] == key)
            .Select(pair => Uri.UnescapeDataString(pair[1]))
            .Single();

    private static object Product(string handle, string name, int priceInCents)
        => new { id = priceInCents, handle, name, price_in_cents = priceInCents, interval = 1, interval_unit = "month" };

    public class FakeSubscription
    {
        public int Id { get; init; }
        public int CustomerId { get; init; }
        public string ProductHandle { get; init; } = "";
        public string Reference { get; init; } = "";
        public string State { get; set; } = "active";

        public object ToWire() => new
        {
            id = Id,
            state = State,
            reference = Reference,
            currency = "USD",
            product_price_in_cents = ProductHandle == "pro-test" ? 29900 : 2900,
            next_assessment_at = "2027-01-23T10:00:00-05:00",
            product = Product(ProductHandle, ProductHandle, ProductHandle == "pro-test" ? 29900 : 2900)
        };
    }
}
