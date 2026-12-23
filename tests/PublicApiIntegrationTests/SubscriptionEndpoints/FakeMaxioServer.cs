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

/// <summary>
/// In-memory stand-in for the Maxio Advanced Billing API, plugged in below the PublicApi's Maxio
/// HttpClient. It implements the endpoints the integration uses with the behaviour Maxio
/// documents: one customer per reference, 404 on unknown lookups, 409 for a repeated
/// uniqueness_token and 422 with an "errors" array for refused requests.
/// </summary>
public sealed class FakeMaxioServer : HttpMessageHandler
{
    public const string ApiKey = "integration-test-api-key";
    public const string BaseUrl = "http://maxio.test/sandbox";
    public const string ProductFamilyHandle = "test-family";

    private readonly object _sync = new();
    private readonly List<JsonObject> _products = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private readonly HashSet<string> _uniquenessTokens = new();
    private int _nextId = 5000;

    public FakeMaxioServer()
    {
        AddProduct("basic-plan", "Basic Plan", 2900);
        AddProduct("eshop-pro", "Pro Plan", 29900);
        AddProduct("card-only", "Card Only Plan", 999, requireCreditCard: true);
    }

    public List<RecordedRequest> Requests { get; } = new();

    /// <summary>Latency of every call, to widen race windows.</summary>
    public TimeSpan Latency { get; set; } = TimeSpan.Zero;

    /// <summary>When set, every call is answered with this status instead of being processed.</summary>
    public HttpStatusCode? FailWith { get; set; }

    public int? RetryAfterSeconds { get; set; }

    public IReadOnlyList<JsonObject> Customers { get { lock (_sync) { return _customers.ToList(); } } }

    public IReadOnlyList<JsonObject> Subscriptions { get { lock (_sync) { return _subscriptions.ToList(); } } }

    public IReadOnlyList<RecordedRequest> RequestsTo(string method, string pathSuffix)
    {
        lock (_sync)
        {
            return Requests.Where(r => r.Method == method && r.Path.EndsWith(pathSuffix, StringComparison.Ordinal)).ToList();
        }
    }

    public void AddProduct(string handle, string name, long priceInCents, bool requireCreditCard = false)
    {
        lock (_sync)
        {
            _products.Add(new JsonObject
            {
                ["id"] = _nextId++,
                ["name"] = name,
                ["handle"] = handle,
                ["description"] = $"{name} description",
                ["price_in_cents"] = priceInCents,
                ["interval"] = 1,
                ["interval_unit"] = "month",
                ["trial_interval"] = null,
                ["initial_charge_in_cents"] = null,
                ["require_credit_card"] = requireCreditCard,
                ["archived_at"] = null
            });
        }
    }

    public void CancelAllSubscriptions()
    {
        lock (_sync)
        {
            foreach (var subscription in _subscriptions)
            {
                subscription["state"] = "canceled";
                subscription["canceled_at"] = DateTimeOffset.UtcNow.ToString("O");
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var uri = request.RequestUri!;
        lock (_sync)
        {
            Requests.Add(new RecordedRequest(request.Method.Method, uri.AbsolutePath, uri.Query, request.Headers.Authorization?.ToString(), body));
        }

        if (Latency > TimeSpan.Zero)
        {
            await Task.Delay(Latency, cancellationToken);
        }

        if (FailWith is { } failure)
        {
            var failed = Text(failure, "Your request was denied.");
            if (RetryAfterSeconds is { } seconds)
            {
                failed.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            }
            return failed;
        }

        var expectedAuthorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x"));
        if (request.Headers.Authorization?.ToString() != expectedAuthorization)
        {
            return Text(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.");
        }

        var basePath = new Uri(BaseUrl).AbsolutePath;
        if (uri.Host != new Uri(BaseUrl).Host || !uri.AbsolutePath.StartsWith(basePath + "/", StringComparison.Ordinal))
        {
            return Text(HttpStatusCode.NotFound, "");
        }

        var path = Uri.UnescapeDataString(uri.AbsolutePath[basePath.Length..]);
        var query = HttpUtility.ParseQueryString(uri.Query);

        lock (_sync)
        {
            return Route(request.Method.Method, path, query.Get("reference"), query.Get("page"), body);
        }
    }

    private HttpResponseMessage Route(string method, string path, string? reference, string? page, string? body)
    {
        var segments = path.Trim('/').Split('/');

        if (method == "GET" && segments is ["product_families", var family, "products.json"])
        {
            if (family != $"handle:{ProductFamilyHandle}")
            {
                return Text(HttpStatusCode.NotFound, "");
            }
            return Json(HttpStatusCode.OK, Page(_products.Select(p => new JsonObject { ["product"] = p.DeepClone() }), page));
        }

        if (method == "GET" && path == "/customers/lookup.json")
        {
            var customer = _customers.FirstOrDefault(c => (string?)c["reference"] == reference);
            return customer is null
                ? Text(HttpStatusCode.NotFound, "")
                : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (method == "POST" && path == "/customers.json")
        {
            var requested = JsonNode.Parse(body!)!["customer"]!.AsObject();
            var missing = new[] { ("first_name", "First name"), ("last_name", "Last name"), ("email", "Email address") }
                .Where(f => string.IsNullOrWhiteSpace((string?)requested[f.Item1]))
                .Select(f => $"{f.Item2}: cannot be blank.")
                .ToArray();
            if (missing.Length > 0)
            {
                return Errors(HttpStatusCode.UnprocessableEntity, missing);
            }

            if (_customers.Any(c => (string?)c["reference"] == (string?)requested["reference"]))
            {
                return Errors(HttpStatusCode.UnprocessableEntity, "Reference: must be unique - that value has been taken.");
            }

            var customer = requested.DeepClone().AsObject();
            customer["id"] = _nextId++;
            _customers.Add(customer);
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (method == "GET" && segments is ["customers", var customerId, "subscriptions.json"])
        {
            return Json(HttpStatusCode.OK, Page(_subscriptions
                .Where(s => s["customer"]!["id"]!.ToString() == customerId)
                .Select(s => new JsonObject { ["subscription"] = s.DeepClone() }), page));
        }

        if (method == "GET" && segments is ["subscriptions", var file] && file.EndsWith(".json", StringComparison.Ordinal))
        {
            var subscription = _subscriptions.FirstOrDefault(s => s["id"]!.ToString() == file[..^5]);
            return subscription is null
                ? Text(HttpStatusCode.NotFound, "")
                : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        if (method == "POST" && path == "/subscriptions.json")
        {
            return CreateSubscription(JsonNode.Parse(body!)!.AsObject());
        }

        return Text(HttpStatusCode.NotFound, "");
    }

    private HttpResponseMessage CreateSubscription(JsonObject payload)
    {
        var token = (string?)payload["uniqueness_token"];
        if (token is not null && !_uniquenessTokens.Add(token))
        {
            return Errors(HttpStatusCode.Conflict, "DuplicatePrevention::DuplicateSubmissionError");
        }

        var requested = payload["subscription"]!.AsObject();
        var product = _products.FirstOrDefault(p => (string?)p["handle"] == (string?)requested["product_handle"]);
        var customer = _customers.FirstOrDefault(c => (string?)c["reference"] == (string?)requested["customer_reference"]);
        if (product is null)
        {
            return Errors(HttpStatusCode.UnprocessableEntity, "Product: cannot be blank.");
        }
        if (customer is null)
        {
            return Errors(HttpStatusCode.UnprocessableEntity, "Customer: cannot be blank.");
        }

        var collectionMethod = (string?)requested["payment_collection_method"] ?? "automatic";
        if (collectionMethod == "automatic")
        {
            return Errors(HttpStatusCode.UnprocessableEntity, "No payment method was on file for the balance");
        }
        if ((bool)product["require_credit_card"]!)
        {
            return Errors(HttpStatusCode.UnprocessableEntity, "Payment profile: cannot be blank.");
        }

        var now = DateTimeOffset.UtcNow;
        var subscription = new JsonObject
        {
            ["id"] = _nextId++,
            ["state"] = "active",
            ["product_price_in_cents"] = product["price_in_cents"]!.DeepClone(),
            ["currency"] = "USD",
            ["payment_collection_method"] = collectionMethod,
            ["created_at"] = now.ToString("O"),
            ["activated_at"] = now.ToString("O"),
            ["current_period_started_at"] = now.ToString("O"),
            ["current_period_ends_at"] = now.AddMonths(1).ToString("O"),
            ["next_assessment_at"] = now.AddMonths(1).ToString("O"),
            ["canceled_at"] = null,
            ["customer"] = customer.DeepClone(),
            ["product"] = product.DeepClone()
        };
        _subscriptions.Add(subscription);
        return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
    }

    private static JsonArray Page(IEnumerable<JsonObject> items, string? page)
    {
        // Small collections: everything is on page 1, later pages are empty - as Maxio does.
        return page is null or "1" ? new JsonArray(items.Cast<JsonNode>().ToArray()) : new JsonArray();
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Errors(HttpStatusCode status, params string[] errors) =>
        Json(status, new JsonObject { ["errors"] = new JsonArray(errors.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()) });

    private static HttpResponseMessage Text(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };

    public sealed record RecordedRequest(string Method, string Path, string Query, string? Authorization, string? Body)
    {
        public JsonDocument BodyJson() => JsonDocument.Parse(Body!);
    }
}
