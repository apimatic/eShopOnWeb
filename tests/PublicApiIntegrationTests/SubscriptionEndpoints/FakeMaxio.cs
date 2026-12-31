#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>How a create request to the fake should fail.</summary>
public enum Fault
{
    None,

    /// <summary>The write is applied, then the connection drops before the answer arrives.</summary>
    DropAfterApplying,

    /// <summary>The connection drops and nothing is applied.</summary>
    DropBeforeApplying,

    /// <summary>Maxio refuses the write with a 422.</summary>
    Refuse
}

/// <summary>
/// An in-memory stand-in for the handful of Maxio routes the integration calls, plugged in below the real SDK.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<(int Id, string Reference)> _customers = new();
    private readonly List<(int Id, int CustomerId, string Handle, string Reference, string State)> _subscriptions = new();
    private int _nextId = 1000;

    public Fault CustomerFault { get; set; }
    public Fault SubscriptionFault { get; set; }
    public TimeSpan CreateDelay { get; set; }

    public List<Uri> Requests { get; } = new();
    public int CustomerCreates { get; private set; }
    public int SubscriptionCreates { get; private set; }
    public string LastSubscriptionBody { get; private set; }

    public int CustomerCount { get { lock (_gate) { return _customers.Count; } } }
    public int SubscriptionCount { get { lock (_gate) { return _subscriptions.Count; } } }

    public void SetState(string state)
    {
        lock (_gate)
        {
            for (var i = 0; i < _subscriptions.Count; i++)
            {
                _subscriptions[i] = _subscriptions[i] with { State = state };
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        if (request.Method == HttpMethod.Post)
        {
            await Task.Delay(CreateDelay, cancellationToken);
        }

        lock (_gate)
        {
            Requests.Add(request.RequestUri);
            var path = request.RequestUri!.AbsolutePath;

            if (path.Contains("/product_families/"))
            {
                return Json(HttpStatusCode.OK, new JsonArray(
                    Product("pro-plan", "Pro Plan", 29900),
                    Product("basic-plan", "Basic Plan", 2900),
                    Product("retired-plan", "Retired Plan", 100, archived: true)));
            }

            if (path.EndsWith("/customers/lookup.json"))
            {
                var reference = Query(request.RequestUri, "reference");
                var found = _customers.FirstOrDefault(c => c.Reference == reference);
                return found.Id == 0 ? NotFound() : Json(HttpStatusCode.OK, Customer(found.Id, found.Reference));
            }

            if (path.EndsWith("/customers.json") && request.Method == HttpMethod.Post)
            {
                return CreateCustomer(JsonNode.Parse(body!)!["customer"]!);
            }

            if (path.EndsWith("/subscriptions/lookup.json"))
            {
                var reference = Query(request.RequestUri, "reference");
                var found = _subscriptions.FirstOrDefault(s => s.Reference == reference);
                return found.Id == 0 ? NotFound() : Json(HttpStatusCode.OK, Subscription(found));
            }

            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                LastSubscriptionBody = body;
                return CreateSubscription(JsonNode.Parse(body!)!["subscription"]!);
            }

            if (path.EndsWith("/subscriptions.json"))
            {
                var segments = path.Split('/');
                var customerId = int.Parse(segments[^2]);
                return Json(HttpStatusCode.OK, new JsonArray(_subscriptions
                    .Where(s => s.CustomerId == customerId)
                    .Select(s => (JsonNode)Subscription(s))
                    .ToArray()));
            }

            return NotFound();
        }
    }

    private HttpResponseMessage CreateCustomer(JsonNode customer)
    {
        CustomerCreates++;
        var fault = CustomerFault;
        if (fault == Fault.DropBeforeApplying)
        {
            throw new HttpRequestException("connection reset");
        }

        var reference = (string)customer["reference"];
        if (fault == Fault.Refuse || _customers.Any(c => c.Reference == reference))
        {
            return Json(HttpStatusCode.UnprocessableEntity, Errors("Reference: has already been taken."));
        }

        var id = _nextId++;
        _customers.Add((id, reference));

        return fault == Fault.DropAfterApplying
            ? throw new HttpRequestException("connection reset")
            : Json(HttpStatusCode.Created, Customer(id, reference));
    }

    private HttpResponseMessage CreateSubscription(JsonNode subscription)
    {
        SubscriptionCreates++;
        var fault = SubscriptionFault;
        if (fault == Fault.DropBeforeApplying)
        {
            throw new HttpRequestException("connection reset");
        }

        if (fault == Fault.Refuse)
        {
            return Json(HttpStatusCode.UnprocessableEntity, Errors("Product: cannot be subscribed to."));
        }

        var created = (Id: _nextId++,
            CustomerId: (int)subscription["customer_id"],
            Handle: (string)subscription["product_handle"],
            Reference: (string)subscription["reference"],
            State: "active");
        _subscriptions.Add(created);

        return fault == Fault.DropAfterApplying
            ? throw new HttpRequestException("connection reset")
            : Json(HttpStatusCode.Created, Subscription(created));
    }

    private static JsonObject Product(string handle, string name, long price, bool archived = false) => new()
    {
        ["product"] = new JsonObject
        {
            ["handle"] = handle,
            ["name"] = name,
            ["price_in_cents"] = price,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["archived_at"] = archived ? "2020-01-01T00:00:00Z" : null
        }
    };

    private static JsonObject Customer(int id, string reference) => new()
    {
        ["customer"] = new JsonObject { ["id"] = id, ["reference"] = reference }
    };

    private static JsonObject Subscription((int Id, int CustomerId, string Handle, string Reference, string State) s) => new()
    {
        ["subscription"] = new JsonObject
        {
            ["id"] = s.Id,
            ["state"] = s.State,
            ["reference"] = s.Reference,
            ["currency"] = "USD",
            ["product_price_in_cents"] = s.Handle == "pro-plan" ? 29900 : 2900,
            ["next_assessment_at"] = "2030-02-01T00:00:00Z",
            ["created_at"] = "2030-01-01T00:00:00Z",
            ["product"] = Product(s.Handle, s.Handle, 0)["product"]!.DeepClone()
        }
    };

    private static JsonObject Errors(string message) => new() { ["errors"] = new JsonArray(message) };

    private static string Query(Uri uri, string name) => uri.Query.TrimStart('?')
        .Split('&')
        .Select(pair => pair.Split('=', 2))
        .Where(pair => pair[0] == name)
        .Select(pair => Uri.UnescapeDataString(pair[1]))
        .FirstOrDefault();

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };
}
