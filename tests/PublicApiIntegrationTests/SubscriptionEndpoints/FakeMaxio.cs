using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Stands in for the Maxio API at the network boundary, mimicking behavior observed on a real site:
/// unique references, sign-ups that are visible as "pending" before they complete, 20 results per page unless told otherwise, and no card-less "automatic" sign-ups.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string BaseUrl = "https://maxio.test/some/prefix";
    public const string Family = "test-family";

    private readonly object _lock = new();
    private int _nextId = 1000;

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Called before each request; a non-null result is returned in place of the normal response.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    /// <summary>When true, the next subscription is created but the connection drops before the response.</summary>
    public bool DropNextSubscriptionResponse { get; set; }

    private static readonly JsonObject[] Products =
    {
        Product(1, "gold", 29900), Product(2, "silver", 2950), Product(3, "card-only", 500), Product(4, null, 100)
    };

    private static JsonObject Product(int id, string? handle, int price) => new()
    {
        ["id"] = id, ["handle"] = handle, ["name"] = $"Plan {id}", ["price_in_cents"] = price, ["interval"] = 1, ["interval_unit"] = "month"
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Delay(20, cancellationToken); // Lets concurrent requests overlap.

        HttpResponseMessage response;
        lock (_lock)
        {
            Requests.Add(request);
            response = Intercept(request) ?? Respond(request, body);
        }

        if (response.StatusCode != HttpStatusCode.Created || !request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
        {
            return response;
        }

        await Task.Delay(300, cancellationToken);
        lock (_lock)
        {
            var created = Subscriptions.Single(s => (string?)s["reference"] == (string?)body!["subscription"]!["reference"]);
            Activate(created);
            return Json(new JsonObject { ["subscription"] = created.DeepClone() }, HttpStatusCode.Created);
        }
    }

    private static void Activate(JsonObject subscription)
    {
        subscription["state"] = "active";
        subscription["next_assessment_at"] = "2030-02-01T10:00:00+05:00";
    }

    private HttpResponseMessage Respond(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.GetLeftPart(UriPartial.Path);
        if (!path.StartsWith(BaseUrl + "/"))
        {
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }

        path = path[(BaseUrl.Length + 1)..];
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        return (request.Method.Method, path.Split('/')) switch
        {
            ("GET", ["site.json"]) => Json(new JsonObject { ["site"] = new JsonObject { ["currency"] = "USD", ["relationship_invoicing_enabled"] = true } }),
            ("GET", ["product_families", $"handle:{Family}", "products.json"]) => Page(Products, "product", query["page"], query["per_page"]),
            ("GET", ["customers", "lookup.json"]) => Lookup(Customers, "customer", query["reference"]),
            ("GET", ["customers", var id, "subscriptions.json"]) => Page(Subscriptions.Where(s => s["customer_id"]!.ToString() == id), "subscription", query["page"], query["per_page"]),
            ("GET", ["subscriptions", "lookup.json"]) => Lookup(Subscriptions, "subscription", query["reference"]),
            ("POST", ["customers.json"]) => Create(Customers, "customer", body!["customer"]!.AsObject()),
            ("POST", ["subscriptions.json"]) => CreateSubscription(body!["subscription"]!.AsObject()),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
    }

    private HttpResponseMessage CreateSubscription(JsonObject subscription)
    {
        var product = Products.Single(p => (string?)p["handle"] == (string?)subscription["product_handle"]);
        if ((string?)product["handle"] == "card-only")
        {
            return Error("Payment profile: cannot be blank.");
        }

        if ((string?)subscription["payment_collection_method"] != "remittance")
        {
            return Error("No payment method was on file for the balance");
        }

        AddDetails(subscription, product);
        var response = Create(Subscriptions, "subscription", subscription);
        if (DropNextSubscriptionResponse)
        {
            DropNextSubscriptionResponse = false;
            Activate(Subscriptions[^1]);
            throw new HttpRequestException("Connection reset");
        }

        return response;
    }

    public void AddSubscription(int customerId, string planHandle, string state)
    {
        var subscription = new JsonObject { ["id"] = _nextId++, ["customer_id"] = customerId };
        AddDetails(subscription, Products.Single(p => (string?)p["handle"] == planHandle));
        subscription["state"] = state;
        Subscriptions.Add(subscription);
    }

    private static void AddDetails(JsonObject subscription, JsonObject product)
    {
        subscription["state"] = "pending";
        subscription["currency"] = "USD";
        subscription["product_price_in_cents"] = product["price_in_cents"]!.DeepClone();
        subscription["product"] = product.DeepClone();
    }

    private HttpResponseMessage Create(List<JsonObject> records, string name, JsonObject record)
    {
        if (Find(records, (string?)record["reference"]) is not null)
        {
            return Error("Reference: must be unique - that value has been taken.");
        }

        record = record.DeepClone().AsObject();
        record["id"] = _nextId++;
        records.Add(record);
        return Json(new JsonObject { [name] = record.DeepClone() }, HttpStatusCode.Created);
    }

    private static HttpResponseMessage Lookup(List<JsonObject> records, string name, string? reference) =>
        Find(records, reference) is { } record
            ? Json(new JsonObject { [name] = record.DeepClone() })
            : new HttpResponseMessage(HttpStatusCode.NotFound);

    private static JsonObject? Find(List<JsonObject> records, string? reference) =>
        records.SingleOrDefault(r => string.Equals((string?)r["reference"], reference, StringComparison.OrdinalIgnoreCase));

    private static HttpResponseMessage Page(IEnumerable<JsonObject> records, string name, string? page, string? perPage)
    {
        var size = int.Parse(perPage ?? "20");
        var items = records.Skip((int.Parse(page ?? "1") - 1) * size).Take(size);
        return Json(new JsonArray(items.Select(r => (JsonNode)new JsonObject { [name] = r.DeepClone() }).ToArray()));
    }

    private static HttpResponseMessage Error(string message) =>
        Json(new JsonObject { ["errors"] = new JsonArray(message) }, HttpStatusCode.UnprocessableEntity);

    private static HttpResponseMessage Json(JsonNode body, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode) { Content = JsonContent.Create(body) };
}
