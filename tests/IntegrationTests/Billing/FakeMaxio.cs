#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

/// <summary>An in-memory Maxio behind the SDK's HttpClient: the real SDK runs, nothing leaves the process.</summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string BaseUrl = "http://maxio.test/base";
    public const string FamilyHandle = "test-family";

    private readonly object _gate = new();
    private readonly List<(HttpMethod Method, string Path, string Body, Uri Uri, string Authorization)> _requests = [];

    public List<JsonObject> Products { get; } =
    [
        Product(1, "gold", "Gold", 29900),
        Product(2, "silver", "Silver", 2900),
        Product(3, "retired", "Retired", 100, archivedAt: "2020-01-01T00:00:00Z")
    ];

    public List<JsonObject> Customers { get; } = [];
    public List<JsonObject> Subscriptions { get; } = [];

    /// <summary>Runs before the request is processed; a non-null response, or a throw, replaces the processing.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Before { get; set; }

    /// <summary>Runs after the request took effect; a throw loses the answer.</summary>
    public Action<HttpRequestMessage>? After { get; set; }

    public bool RelationshipInvoicing { get; set; } = true;

    public TimeSpan Latency { get; set; } = TimeSpan.Zero;

    public IReadOnlyList<(HttpMethod Method, string Path, string Body, Uri Uri, string Authorization)> Requests
    {
        get { lock (_gate) { return _requests.ToList(); } }
    }

    public int Count(HttpMethod method, string path) => Requests.Count(r => r.Method == method && r.Path == path);

    public static JsonObject Product(int id, string handle, string name, long cents, string? archivedAt = null) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = false,
        ["archived_at"] = archivedAt
    };

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);

        lock (_gate)
        {
            _requests.Add((request.Method, path, body, request.RequestUri, request.Headers.Authorization?.ToString() ?? ""));
        }

        if (Latency > TimeSpan.Zero)
        {
            await Task.Delay(Latency, cancellationToken);
        }

        var response = Before?.Invoke(request);
        if (response is null)
        {
            lock (_gate)
            {
                response = Process(request, path, body);
            }

            After?.Invoke(request);
        }

        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Process(HttpRequestMessage request, string path, string body)
    {
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);

        if (request.Method == HttpMethod.Post && path == "/base/customers.json")
        {
            var customer = JsonNode.Parse(body)!["customer"]!.DeepClone().AsObject();
            if (Customers.Any(c => (string?)c["reference"] == (string?)customer["reference"]))
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
            }

            customer["id"] = 1000 + Customers.Count;
            Customers.Add(customer);
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (request.Method == HttpMethod.Post && path == "/base/subscriptions.json")
        {
            var sent = JsonNode.Parse(body)!["subscription"]!;
            var product = Products.Single(p => (string?)p["handle"] == (string?)sent["product_handle"]);

            // As the real one does: automatic collection, the default, needs a card, and there never is one here.
            if ((string?)sent["payment_collection_method"] != (RelationshipInvoicing ? "remittance" : "invoice"))
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("No payment method was on file.") });
            }

            var subscription = new JsonObject
            {
                ["id"] = 5000 + Subscriptions.Count,
                ["state"] = "active",
                ["reference"] = (string?)sent["reference"],
                ["customer"] = new JsonObject { ["id"] = (int)sent["customer_id"]! },
                ["product"] = product.DeepClone(),
                ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                ["currency"] = "USD",
                ["next_assessment_at"] = "2030-02-01T00:00:00Z",
                ["current_period_ends_at"] = "2030-02-01T00:00:00Z",
                ["created_at"] = "2030-01-01T00:00:00Z"
            };
            Subscriptions.Add(subscription);
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        if (path == $"/base/product_families/handle:{FamilyHandle}/products.json")
        {
            var page = int.Parse(query["page"]!);
            var perPage = int.Parse(query["per_page"]!);
            return Json(HttpStatusCode.OK, List("product", Products.Skip((page - 1) * perPage).Take(perPage)));
        }

        if (path == "/base/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "USD", ["relationship_invoicing_enabled"] = RelationshipInvoicing } });
        }

        if (path == "/base/customers/lookup.json")
        {
            return One("customer", Customers.SingleOrDefault(c => (string?)c["reference"] == query["reference"]));
        }

        if (path == "/base/subscriptions/lookup.json")
        {
            return One("subscription", Subscriptions.FirstOrDefault(s => (string?)s["reference"] == query["reference"]));
        }

        if (path.StartsWith("/base/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var id = int.Parse(path.Split('/')[3]);
            return Json(HttpStatusCode.OK, List("subscription", Subscriptions.Where(s => (int)s["customer"]!["id"]! == id)));
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
    }

    private static HttpResponseMessage One(string name, JsonObject? item) => item is null
        ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }
        : Json(HttpStatusCode.OK, new JsonObject { [name] = item.DeepClone() });

    private static JsonArray List(string name, IEnumerable<JsonObject> items) =>
        new(items.Select(i => (JsonNode)new JsonObject { [name] = i.DeepClone() }).ToArray());
}
