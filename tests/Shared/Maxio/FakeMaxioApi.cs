using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Microsoft.eShopWeb.TestSupport.Maxio;

/// <summary>
/// An in-memory stand-in for the Maxio Advanced Billing API, used as the primary <see cref="HttpMessageHandler"/>
/// of the Maxio client in tests. It implements the operations the application uses with the shapes of the
/// OpenAPI specification in <c>maxio-spec/</c>, plus the server behaviour the idempotency design leans on:
/// a customer <c>reference</c> and a subscription <c>reference</c> are each unique per site.
/// Shared (as a linked source file) by the unit tests and the PublicApi functional tests.
/// </summary>
public sealed class FakeMaxioApi : HttpMessageHandler
{
    public const string ApiKey = "test-api-key";
    public const string FamilyHandle = "test-family";
    public const string BaseUrl = "https://fake-site.maxio.test/";

    private readonly object _gate = new();
    private readonly List<JsonObject> _products = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private long _nextId = 1000;

    public FakeMaxioApi()
    {
        AddProduct("pro", "Pro Plan", 29900);
        AddProduct("basic", "Basic Plan", 2900);
    }

    /// <summary>Every request received, in order.</summary>
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>Currency reported by <c>GET /site.json</c>.</summary>
    public string Currency { get; set; } = "USD";

    /// <summary>Artificial latency before a write is applied; widens race windows in concurrency tests.</summary>
    public TimeSpan WriteLatency { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Lets a test replace the response of a request before it is processed (return <c>null</c> to process normally).
    /// </summary>
    public Func<RecordedRequest, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>
    /// Lets a test fail a request after it has been processed, as when the response is lost on the way back.
    /// </summary>
    public Func<RecordedRequest, Exception?>? FailAfterProcessing { get; set; }

    public IReadOnlyList<JsonObject> Customers
    {
        get { lock (_gate) { return _customers.ToList(); } }
    }

    public IReadOnlyList<JsonObject> Subscriptions
    {
        get { lock (_gate) { return _subscriptions.ToList(); } }
    }

    public int CountRequests(HttpMethod method, string pathSuffix) =>
        Requests.Count(request => request.Method == method && request.Path.EndsWith(pathSuffix, StringComparison.Ordinal));

    public JsonObject AddProduct(string? handle, string name, long priceInCents, string family = FamilyHandle, bool archived = false, bool requireCreditCard = false)
    {
        lock (_gate)
        {
            var product = new JsonObject
            {
                ["id"] = _nextId++,
                ["name"] = name,
                ["handle"] = handle,
                ["description"] = null,
                ["price_in_cents"] = priceInCents,
                ["interval"] = 1,
                ["interval_unit"] = "month",
                ["initial_charge_in_cents"] = null,
                ["trial_price_in_cents"] = null,
                ["trial_interval"] = null,
                ["trial_interval_unit"] = null,
                ["archived_at"] = archived ? "2026-01-01T00:00:00Z" : null,
                ["require_credit_card"] = requireCreditCard,
                ["product_family"] = new JsonObject { ["id"] = 1, ["name"] = family, ["handle"] = family }
            };
            _products.Add(product);
            return product;
        }
    }

    /// <summary>Ends a subscription the way a cancellation in Maxio does: the state changes, the reference stays taken.</summary>
    public void Cancel(long subscriptionId)
    {
        lock (_gate)
        {
            var subscription = _subscriptions.Single(candidate => candidate["id"]!.GetValue<long>() == subscriptionId);
            subscription["state"] = "canceled";
            subscription["canceled_at"] = "2026-06-01T00:00:00Z";
        }
    }

    public void SetState(long subscriptionId, string state)
    {
        lock (_gate)
        {
            _subscriptions.Single(candidate => candidate["id"]!.GetValue<long>() == subscriptionId)["state"] = state;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new RecordedRequest(
            request.Method,
            request.RequestUri!.AbsolutePath,
            request.RequestUri.Query,
            request.Headers.Authorization?.ToString(),
            request.Headers.Accept.ToString(),
            request.Content?.Headers.ContentType?.MediaType,
            body);
        Requests.Enqueue(recorded);

        if (Intercept?.Invoke(recorded) is { } intercepted)
        {
            return intercepted;
        }

        if (request.Method == HttpMethod.Post && WriteLatency > TimeSpan.Zero)
        {
            await Task.Delay(WriteLatency, cancellationToken);
        }

        var response = Process(recorded);

        if (FailAfterProcessing?.Invoke(recorded) is { } failure)
        {
            response.Dispose();
            throw failure;
        }

        return response;
    }

    private HttpResponseMessage Process(RecordedRequest request)
    {
        var expectedAuthorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(ApiKey + ":x"));
        if (request.Authorization != expectedAuthorization)
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("HTTP Basic: Access denied.\n", Encoding.UTF8, "application/json") };
        }

        var query = ParseQuery(request.Query);
        var path = Uri.UnescapeDataString(request.Path);

        lock (_gate)
        {
            if (request.Method == HttpMethod.Get && path == "/site.json")
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["currency"] = Currency } });
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal) && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                var family = path["/product_families/".Length..^"/products.json".Length];
                if (!family.StartsWith("handle:", StringComparison.Ordinal) || _products.All(product => Handle(product["product_family"]) != family["handle:".Length..]))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>not found</html>", Encoding.UTF8, "text/html") };
                }

                var matching = _products
                    .Where(product => Handle(product["product_family"]) == family["handle:".Length..] && product["archived_at"] is null)
                    .Select(product => (JsonNode)new JsonObject { ["product"] = product.DeepClone() });
                return Json(HttpStatusCode.OK, Page(matching, query));
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var customer = _customers.FirstOrDefault(candidate => (string?)candidate["reference"] == query.GetValueOrDefault("reference"));
                return customer is null ? Empty(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                return CreateCustomer(request);
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions.json")
            {
                var customerId = long.Parse(query["customer_id"], CultureInfo.InvariantCulture);
                var matching = _subscriptions
                    .Where(subscription => subscription["customer"]!["id"]!.GetValue<long>() == customerId)
                    .OrderByDescending(subscription => subscription["id"]!.GetValue<long>())
                    .Select(subscription => (JsonNode)new JsonObject { ["subscription"] = subscription.DeepClone() });
                return Json(HttpStatusCode.OK, Page(matching, query));
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var subscription = _subscriptions.FirstOrDefault(candidate => (string?)candidate["reference"] == query.GetValueOrDefault("reference"));
                return subscription is null ? Empty(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return CreateSubscription(request);
            }
        }

        return Empty(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage CreateCustomer(RecordedRequest request)
    {
        var customer = JsonNode.Parse(request.Body!)!["customer"]!.AsObject();
        var errors = new JsonArray();
        if (string.IsNullOrWhiteSpace((string?)customer["first_name"])) errors.Add("First name: cannot be blank.");
        if (string.IsNullOrWhiteSpace((string?)customer["last_name"])) errors.Add("Last name: cannot be blank.");
        if (string.IsNullOrWhiteSpace((string?)customer["email"])) errors.Add("Email address: cannot be blank.");
        var reference = (string?)customer["reference"];
        if (reference is not null && _customers.Any(existing => (string?)existing["reference"] == reference))
        {
            errors.Add("Reference: must be unique - that value has been taken.");
        }

        if (errors.Count > 0)
        {
            return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = errors });
        }

        var created = customer.DeepClone().AsObject();
        created["id"] = _nextId++;
        _customers.Add(created);
        return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });
    }

    private HttpResponseMessage CreateSubscription(RecordedRequest request)
    {
        var input = JsonNode.Parse(request.Body!)!["subscription"]!.AsObject();
        var handle = (string?)input["product_handle"];
        var productId = input["product_id"]?.GetValue<long>();
        var product = _products.FirstOrDefault(candidate =>
            (handle is not null && (string?)candidate["handle"] == handle) || (productId is not null && candidate["id"]!.GetValue<long>() == productId));
        if (product is null)
        {
            return Errors($"Product with API Handle '{handle}' does not exist for this site.");
        }

        var customerId = input["customer_id"]?.GetValue<long>();
        var customer = _customers.FirstOrDefault(candidate => candidate["id"]!.GetValue<long>() == customerId);
        if (customer is null)
        {
            return Errors("A Customer must be specified for the subscription to be valid.");
        }

        var collectionMethod = (string?)input["payment_collection_method"] ?? "automatic";
        if (collectionMethod == "automatic" || product["require_credit_card"]!.GetValue<bool>())
        {
            // What the real API answers when nothing can be charged at signup.
            return Errors("No payment method was on file for the $" + (product["price_in_cents"]!.GetValue<long>() / 100m).ToString("0.00", CultureInfo.InvariantCulture) + " balance");
        }

        var reference = (string?)input["reference"];
        if (reference is not null && _subscriptions.Any(existing => (string?)existing["reference"] == reference))
        {
            return Errors("Reference: must be unique - that value has been taken.");
        }

        var created = new JsonObject
        {
            ["id"] = _nextId++,
            ["state"] = "active",
            ["reference"] = reference,
            ["balance_in_cents"] = product["price_in_cents"]!.GetValue<long>(),
            ["product_price_in_cents"] = product["price_in_cents"]!.GetValue<long>(),
            ["currency"] = Currency,
            ["current_period_started_at"] = "2026-12-23T15:40:14+05:00",
            ["current_period_ends_at"] = "2027-01-23T15:40:14+05:00",
            ["next_assessment_at"] = "2027-01-23T15:40:14+05:00",
            ["activated_at"] = "2026-12-23T15:40:15+05:00",
            ["created_at"] = "2026-12-23T15:40:14+05:00",
            ["canceled_at"] = null,
            ["payment_collection_method"] = collectionMethod,
            ["customer"] = customer.DeepClone(),
            ["product"] = product.DeepClone()
        };
        _subscriptions.Add(created);
        return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
    }

    private static string? Handle(JsonNode? node) => (string?)node?["handle"];

    private static JsonArray Page(IEnumerable<JsonNode> items, IReadOnlyDictionary<string, string> query)
    {
        var page = int.Parse(query.GetValueOrDefault("page", "1"), CultureInfo.InvariantCulture);
        var perPage = Math.Min(200, int.Parse(query.GetValueOrDefault("per_page", "20"), CultureInfo.InvariantCulture));
        return new JsonArray(items.Skip((page - 1) * perPage).Take(perPage).ToArray());
    }

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair.Length > 1 ? pair[1] : string.Empty));

    private static HttpResponseMessage Errors(params string[] messages) =>
        Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(messages.Select(message => (JsonNode)JsonValue.Create(message)!).ToArray()) });

    private static HttpResponseMessage Json(HttpStatusCode statusCode, JsonNode body) =>
        new(statusCode) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Empty(HttpStatusCode statusCode) =>
        new(statusCode) { Content = new StringContent(string.Empty, Encoding.UTF8, "application/json") };

    public sealed record RecordedRequest(HttpMethod Method, string Path, string Query, string? Authorization, string Accept, string? ContentType, string? Body)
    {
        public JsonNode? Json => Body is null ? null : JsonNode.Parse(Body);
    }
}
