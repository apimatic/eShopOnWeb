using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

/// <summary>
/// In-memory stand-in for the Maxio API that enforces unique references the way the real one does.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _sync = new();
    private long _nextId = 1000;

    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<HttpRequestMessage> Requests { get; } = new();
    public bool RelationshipInvoicing { get; set; } = true;
    public string LastCollectionMethod { get; private set; } = "";

    /// <summary>Runs before a request is handled; a returned response replaces the normal one.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Before { get; set; }

    /// <summary>Runs after a request took effect; a returned response replaces the normal one.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? After { get; set; }

    public FakeMaxio AddProduct(string? handle, long priceInCents, bool requireCard = false, string? archivedAt = null)
    {
        Products.Add(new JsonObject
        {
            ["id"] = _nextId++,
            ["name"] = $"{handle} name",
            ["handle"] = handle,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requireCard,
            ["archived_at"] = archivedAt
        });
        return this;
    }

    public int CountCalls(HttpMethod method, string pathEnd) =>
        Requests.Count(r => r.Method == method && r.RequestUri!.AbsolutePath.EndsWith(pathEnd));

    public static HttpResponseMessage Respond(HttpStatusCode status, string body = "") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Yield();
        lock (_sync)
        {
            Requests.Add(request);
            return Before?.Invoke(request) ?? Intercept(Handle(request, body));
        }

        HttpResponseMessage Intercept(HttpResponseMessage response) => After?.Invoke(request) ?? response;
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (path.EndsWith("/site.json"))
        {
            return Ok(new JsonObject { ["site"] = new JsonObject { ["currency"] = "USD", ["relationship_invoicing_enabled"] = RelationshipInvoicing } });
        }

        if (path.EndsWith("/products.json"))
        {
            if (!Uri.UnescapeDataString(path).Contains("/product_families/handle:family/"))
            {
                return Respond(HttpStatusCode.NotFound);
            }
            var pageSize = int.Parse(query["per_page"]!);
            return Ok(Wrap("product", Products.Skip((int.Parse(query["page"]!) - 1) * pageSize).Take(pageSize)));
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/lookup.json"))
        {
            var isCustomer = path.Contains("/customers/");
            var match = (isCustomer ? Customers : Subscriptions).FirstOrDefault(r => HasReference(r, query["reference"]));
            return match is null
                ? Respond(HttpStatusCode.NotFound)
                : Ok(new JsonObject { [isCustomer ? "customer" : "subscription"] = match.DeepClone() });
        }

        if (request.Method == HttpMethod.Get)
        {
            var customerId = long.Parse(path.Split('/')[^2]);
            return Ok(Wrap("subscription", Subscriptions.Where(s => (long)s["customer_id"]! == customerId)));
        }

        var kind = path.EndsWith("/customers.json") ? "customer" : "subscription";
        var records = kind == "customer" ? Customers : Subscriptions;
        var record = body![kind]!.DeepClone().AsObject();
        if (records.Any(r => HasReference(r, (string?)record["reference"])))
        {
            return Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");
        }

        record["id"] = _nextId++;
        if (kind == "subscription")
        {
            var product = Products.Single(p => (string?)p["handle"] == (string?)record["product_handle"]);
            LastCollectionMethod = (string)record["payment_collection_method"]!;
            record["state"] = "active";
            record["currency"] = "USD";
            record["product"] = product.DeepClone();
            record["product_price_in_cents"] = (long)product["price_in_cents"]!;
            record["next_assessment_at"] = "2027-01-31T15:50:56+05:00";
            record["created_at"] = $"2026-12-31T15:50:{_nextId % 60:00}+05:00";
        }
        records.Add(record);
        return Ok(new JsonObject { [kind] = record.DeepClone() }, HttpStatusCode.Created);
    }

    private static bool HasReference(JsonObject record, string? reference) =>
        string.Equals((string?)record["reference"], reference, StringComparison.OrdinalIgnoreCase);

    private static JsonArray Wrap(string kind, IEnumerable<JsonObject> records) =>
        new(records.Select(r => (JsonNode)new JsonObject { [kind] = r.DeepClone() }).ToArray());

    private static HttpResponseMessage Ok(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) => Respond(status, body.ToJsonString());
}
