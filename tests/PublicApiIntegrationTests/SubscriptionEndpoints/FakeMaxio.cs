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
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

public enum Fault
{
    None,
    ConnectionLostBeforeWrite,
    ConnectionLostAfterWrite,
    UnreadableAnswerAfterWrite,
    Status
}

/// <summary>
/// Stands in for Maxio at the transport level, so the real SDK runs in every test. It deliberately accepts duplicate
/// subscription references, because Maxio does not document that it refuses them.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public record Customer(int Id, string Reference, string Email);

    public record Subscription(int Id, int CustomerId, string Reference, string PlanHandle, string? CollectionMethod = null)
    {
        public string State { get; set; } = "active";
        public bool CancelAtEndOfPeriod { get; set; }
    }

    public const string NextBilling = "2031-02-03T04:05:06-05:00";

    private readonly object _lock = new();
    private readonly Dictionary<string, string> _lastPost = new();
    private int _nextId = 1000;

    public List<Customer> Customers { get; } = new();
    public List<Subscription> Subscriptions { get; } = new();
    public List<(HttpMethod Method, Uri Uri)> Requests { get; } = new();
    public Dictionary<string, (Fault Fault, HttpStatusCode Status, string Body)> Faults { get; } = new();
    public TimeSpan WriteDelay { get; set; }
    public bool EndlessCatalog { get; set; }
    public bool RelationshipInvoicing { get; set; } = true;

    public int Count(HttpMethod method, string path)
    {
        lock (_lock) return Requests.Count(r => r.Method == method && r.Uri.AbsolutePath.EndsWith(path));
    }

    public void Fail(string path, Fault fault, HttpStatusCode status = HttpStatusCode.OK, string body = "") =>
        Faults[path] = (fault, status, body);

    /// <summary>Like <see cref="Fail"/>, but leaves reads of the same path alone.</summary>
    public void FailPosts(string path, Fault fault, HttpStatusCode status = HttpStatusCode.OK, string body = "") =>
        Fail("POST " + path, fault, status, body);

    /// <summary>Carries out the last write to a path, as if it had been stuck on the way.</summary>
    public void LandLate(string path)
    {
        lock (_lock) Handle(HttpMethod.Post, new Uri("https://maxio.invalid" + path), _lastPost[path]);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_lock)
        {
            Requests.Add((request.Method, request.RequestUri));
            if (request.Method == HttpMethod.Post) _lastPost[path] = body!;
        }

        if (request.Method == HttpMethod.Post && WriteDelay > TimeSpan.Zero)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        var fault = Faults.FirstOrDefault(f => f.Key.StartsWith("POST ")
            ? request.Method == HttpMethod.Post && path == f.Key[5..]
            : path.EndsWith(f.Key)).Value;
        if (fault.Fault == Fault.ConnectionLostBeforeWrite) throw new HttpRequestException("connection reset");
        if (fault.Fault == Fault.Status) return Answer(fault.Status, fault.Body);

        HttpResponseMessage response;
        lock (_lock) response = Handle(request.Method, request.RequestUri, body);
        response.RequestMessage = request;

        return fault.Fault switch
        {
            Fault.ConnectionLostAfterWrite => throw new HttpRequestException("connection reset"),
            Fault.UnreadableAnswerAfterWrite => Answer(HttpStatusCode.Created, "<html>gateway</html>"),
            _ => response
        };
    }

    private HttpResponseMessage Handle(HttpMethod method, Uri uri, string? body)
    {
        var path = uri.AbsolutePath;
        var query = HttpUtility.ParseQueryString(uri.Query);

        if (method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            var customer = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string)customer["reference"]!;
            if (Customers.Any(c => c.Reference == reference))
                return Answer(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");
            Customers.Add(new Customer(_nextId++, reference, (string)customer["email"]!));
            return Answer(HttpStatusCode.Created, Json(Customers[^1]));
        }
        if (method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            var subscription = JsonNode.Parse(body!)!["subscription"]!;
            var collectionMethod = (string?)subscription["payment_collection_method"];
            if (collectionMethod != (RelationshipInvoicing ? "remittance" : "invoice")) // Observed on the sandbox.
                return Answer(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file"]}""");
            Subscriptions.Add(new Subscription(_nextId++, (int)subscription["customer_id"]!,
                (string)subscription["reference"]!, (string)subscription["product_handle"]!, collectionMethod));
            return Answer(HttpStatusCode.Created, Json(Subscriptions[^1]));
        }
        if (path.EndsWith("/product_families/handle%3Atest-family/products.json"))
        {
            return Answer(HttpStatusCode.OK, EndlessCatalog
                ? "[" + string.Join(",", Enumerable.Range(0, 200).Select(i => Product($"plan-{query["page"]}-{i}", 100))) + "]"
                : $"[{Product("gold", 29900)},{Product("silver", 2900)},{Product("retired", 100, "\"2020-01-01T00:00:00Z\"")}]");
        }
        if (path.EndsWith("/site.json"))
        {
            return Answer(HttpStatusCode.OK,
                $$$"""{"site":{"id":1,"relationship_invoicing_enabled":{{{(RelationshipInvoicing ? "true" : "false")}}}}}""");
        }
        if (path.EndsWith("/customers/lookup.json"))
        {
            var found = Customers.SingleOrDefault(c => c.Reference == query["reference"]);
            return found is null ? Answer(HttpStatusCode.NotFound, "") : Answer(HttpStatusCode.OK, Json(found));
        }
        if (path.EndsWith("/subscriptions/lookup.json"))
        {
            var found = Subscriptions.FirstOrDefault(s => s.Reference == query["reference"]);
            return found is null ? Answer(HttpStatusCode.NotFound, "") : Answer(HttpStatusCode.OK, Json(found));
        }
        if (path.Contains("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var id = int.Parse(path.Split('/')[^2]);
            return Answer(HttpStatusCode.OK, "[" + string.Join(",", Subscriptions.Where(s => s.CustomerId == id).Select(Json)) + "]");
        }
        return Answer(HttpStatusCode.NotFound, "");
    }

    private static string Product(string handle, int cents, string archivedAt = "null") =>
        $$$"""{"product":{"id":1,"handle":"{{{handle}}}","name":"{{{handle}}} plan","price_in_cents":{{{cents}}},"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":{{{archivedAt}}}}}""";

    private static string Json(Customer c) =>
        JsonSerializer.Serialize(new { customer = new { id = c.Id, reference = c.Reference, email = c.Email } });

    private static string Json(Subscription s)
    {
        var product = Product(s.PlanHandle, s.PlanHandle == "gold" ? 29900 : 2900);
        var root = JsonNode.Parse(product)!.AsObject();
        root["id"] = s.Id;
        root["reference"] = s.Reference;
        root["state"] = s.State;
        root["currency"] = "USD";
        root["cancel_at_end_of_period"] = s.CancelAtEndOfPeriod;
        root["product_price_in_cents"] = s.PlanHandle == "gold" ? 29900 : 2900;
        root["current_period_ends_at"] = NextBilling;
        return $$$"""{"subscription":{{{root.ToJsonString()}}}}""";
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
