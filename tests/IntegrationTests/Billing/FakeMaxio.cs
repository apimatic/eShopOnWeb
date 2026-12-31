#nullable enable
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

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

/// <summary>A stand-in for a Maxio site, plugged in below the SDK so that everything above the network is real.</summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string Family = "test-family";

    private readonly object _sync = new();
    private int _nextId = 1000;

    public List<JsonObject> Products { get; } = new() { Product("pro", 29900), Product("basic", 2900) };
    public Dictionary<string, JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<(string Method, Uri Uri, string? Authorization, string? Body)> Requests { get; } = new();

    /// <summary>Runs instead of the normal handling when it returns a response, or throws.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Before { get; set; }
    /// <summary>Runs once the request took effect; throwing here loses the answer but not the write.</summary>
    public Action<HttpRequestMessage>? After { get; set; }

    public int Posts(string path) => Requests.Count(r => r.Method == "POST" && r.Uri.AbsolutePath.EndsWith(path));

    public static JsonObject Product(string handle, long cents, string family = Family) => new()
    {
        ["id"] = Math.Abs(handle.GetHashCode()),
        ["name"] = handle + " plan",
        ["handle"] = handle,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = false,
        ["product_family"] = new JsonObject { ["id"] = 1, ["handle"] = family }
    };

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_sync)
        {
            Requests.Add((request.Method.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
        }

        await Task.Delay(20, cancellationToken);   // lets concurrent requests overlap

        HttpResponseMessage response;
        lock (_sync)
        {
            response = Before?.Invoke(request) ?? Handle(request, body);
            After?.Invoke(request);
        }

        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, string? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var isPost = request.Method == HttpMethod.Post;

        if (path.EndsWith("/site.json"))
        {
            return Ok(new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR", ["relationship_invoicing_enabled"] = true } });
        }

        if (path.EndsWith("/products.json"))
        {
            var perPage = int.Parse(query["per_page"]!);
            var page = Products.Skip((int.Parse(query["page"]!) - 1) * perPage).Take(perPage);
            return Ok(new JsonArray(page.Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() }).ToArray()));
        }

        if (path.EndsWith("/customers/lookup.json"))
        {
            return Customers.TryGetValue(query["reference"]!, out var customer)
                ? Ok(new JsonObject { ["customer"] = customer.DeepClone() })
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (path.EndsWith("/customers.json") && isPost)
        {
            var customer = JsonNode.Parse(body!)!["customer"]!.DeepClone().AsObject();
            var reference = customer["reference"]!.GetValue<string>();
            if (Customers.ContainsKey(reference))
            {
                return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique"]}""");
            }

            customer["id"] = _nextId++;
            Customers[reference] = customer;
            return Ok(new JsonObject { ["customer"] = customer.DeepClone() }, HttpStatusCode.Created);
        }

        if (path.EndsWith("/subscriptions/lookup.json"))
        {
            var found = Subscriptions.FirstOrDefault(s => s["reference"]?.GetValue<string>() == query["reference"]);
            return found is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Ok(new JsonObject { ["subscription"] = found.DeepClone() });
        }

        if (path.EndsWith("/subscriptions.json") && isPost)
        {
            var sent = JsonNode.Parse(body!)!["subscription"]!;
            var product = Products.Single(p => p["handle"]!.GetValue<string>() == sent["product_handle"]!.GetValue<string>());
            var subscription = AddSubscription(sent["customer_id"]!.GetValue<int>(), product, sent["reference"]!.GetValue<string>());
            return Ok(new JsonObject { ["subscription"] = subscription.DeepClone() }, HttpStatusCode.Created);
        }

        if (path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[^2]);
            return Ok(new JsonArray(Subscriptions.Where(s => s["customer"]!["id"]!.GetValue<int>() == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray()));
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public JsonObject AddSubscription(int customerId, JsonObject product, string reference)
    {
        var subscription = new JsonObject
        {
            ["id"] = _nextId++,
            ["state"] = "active",
            ["reference"] = reference,
            ["currency"] = "EUR",
            ["product_price_in_cents"] = product["price_in_cents"]!.DeepClone(),
            ["next_assessment_at"] = "2027-02-01T00:00:00Z",
            ["cancel_at_end_of_period"] = false,
            ["customer"] = new JsonObject { ["id"] = customerId },
            ["product"] = product.DeepClone()
        };
        Subscriptions.Add(subscription);
        return subscription;
    }

    private static HttpResponseMessage Ok(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) =>
        Json(status, body.ToJsonString(new JsonSerializerOptions()));
}
