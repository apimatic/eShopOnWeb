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

public enum Fault
{
    None,
    DropBeforeActing,
    DropAfterActing
}

/// <summary>A stateful stand-in for Maxio, plugged in underneath the SDK's HttpClient.</summary>
public class FakeMaxio : HttpMessageHandler
{
    public record Sent(HttpMethod Method, Uri Uri, string? Body);

    public record FakeSubscription(int Id, int CustomerId, string Reference, string PlanHandle)
    {
        public string State { get; set; } = "active";
    }

    private readonly object _gate = new();
    private int _nextId = 100;

    public List<Sent> Requests { get; } = new();
    public Dictionary<string, int> Customers { get; } = new();
    public List<FakeSubscription> Subscriptions { get; } = new();

    public Fault CustomerFault { get; set; }
    public Fault SubscriptionFault { get; set; }
    public (HttpStatusCode Status, string Body)? SubscriptionRefusal { get; set; }
    public HttpStatusCode? EverythingFailsWith { get; set; }
    public TimeSpan CreateDelay { get; set; }

    public int Posts(string path) =>
        Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var uri = request.RequestUri!;

        lock (_gate)
        {
            Requests.Add(new Sent(request.Method, uri, body));
        }

        if (request.Method == HttpMethod.Post)
        {
            await Task.Delay(CreateDelay, cancellationToken);
        }

        lock (_gate)
        {
            return Handle(request.Method, uri, body);
        }
    }

    private HttpResponseMessage Handle(HttpMethod method, Uri uri, string? body)
    {
        if (EverythingFailsWith is { } failure)
        {
            return Respond(failure, "{}");
        }

        var path = uri.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);

        if (path.StartsWith("/product_families/") && path.EndsWith("/products.json"))
        {
            return Respond(HttpStatusCode.OK, new[]
            {
                new { product = Product("eshop-pro") },
                new { product = Product("basic-plan") },
                new { product = Product("retired-plan") }
            });
        }

        if (path == "/customers/lookup.json")
        {
            var reference = query["reference"]!;
            return Customers.TryGetValue(reference, out var id)
                ? Respond(HttpStatusCode.OK, new { customer = new { id, reference } })
                : Respond(HttpStatusCode.NotFound, "");
        }

        if (path == "/customers.json" && method == HttpMethod.Post)
        {
            if (CustomerFault == Fault.DropBeforeActing) throw new HttpRequestException("connection reset");

            var reference = JsonDocument.Parse(body!).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
            if (Customers.ContainsKey(reference))
            {
                return Respond(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference must be unique" } });
            }

            var id = Customers[reference] = ++_nextId;
            if (CustomerFault == Fault.DropAfterActing) throw new HttpRequestException("connection reset");
            return Respond(HttpStatusCode.Created, new { customer = new { id, reference } });
        }

        if (path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[2]);
            return Respond(HttpStatusCode.OK,
                Subscriptions.Where(s => s.CustomerId == customerId).Select(s => new { subscription = Json(s) }).ToArray());
        }

        if (path == "/subscriptions.json" && method == HttpMethod.Post)
        {
            if (SubscriptionRefusal is { } refusal) return Respond(refusal.Status, refusal.Body);
            if (SubscriptionFault == Fault.DropBeforeActing) throw new HttpRequestException("connection reset");

            var sent = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
            var created = new FakeSubscription(++_nextId,
                sent.GetProperty("customer_id").GetInt32(),
                sent.GetProperty("reference").GetString()!,
                sent.GetProperty("product_handle").GetString()!);
            Subscriptions.Add(created);

            if (SubscriptionFault == Fault.DropAfterActing) throw new HttpRequestException("connection reset");
            return Respond(HttpStatusCode.Created, new { subscription = Json(created) });
        }

        if (path == "/subscriptions/lookup.json")
        {
            var found = Subscriptions.FirstOrDefault(s => s.Reference == query["reference"]);
            return found is null
                ? Respond(HttpStatusCode.NotFound, "")
                : Respond(HttpStatusCode.OK, new { subscription = Json(found) });
        }

        return Respond(HttpStatusCode.NotFound, "");
    }

    private static object Product(string handle) => new
    {
        id = 1,
        handle,
        name = handle,
        price_in_cents = handle == "eshop-pro" ? 29900 : 2900,
        interval = 1,
        interval_unit = "month",
        archived_at = handle == "retired-plan" ? "2026-01-01T00:00:00Z" : null
    };

    private static object Json(FakeSubscription s) => new
    {
        id = s.Id,
        state = s.State,
        reference = s.Reference,
        currency = "USD",
        product_price_in_cents = s.PlanHandle == "eshop-pro" ? 29900 : 2900,
        next_assessment_at = "2027-02-01T00:00:00Z",
        product = Product(s.PlanHandle)
    };

    private static HttpResponseMessage Respond(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };
}
