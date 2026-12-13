using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Dms.IntegrationTests.Infrastructure;

/// <summary>
/// Deterministischer Ersatz für die Ollama-HTTP-API (version, tags, show, ps, chat, embed). Antworten hängen nur vom
/// Eingabetext ab, damit Pipeline, Validierung, Suche und Assistent ohne echtes Modell reproduzierbar getestet werden.
/// </summary>
public sealed partial class StubOllama : HttpMessageHandler
{
    public const string BaseUrl = "http://ollama.test:11434";
    public const string TextModel = "test-llm:8b";
    public const string EmbeddingModel = "test-embed";
    public const int Dimensions = 64;
    public const string AssistantAnswer = "Die Wartung der Gasheizung kostete 238,00 € [1].";

    /// <summary>Eingabetext mit diesem Inhalt liefert eine korrekte Rechnungsanalyse.</summary>
    public const string InvoiceMarker = "RE-2024-0815";

    /// <summary>Eingabetext mit diesem Inhalt liefert erfundene Werte (Halluzinationen), die die Validierung verwerfen muss.</summary>
    public const string HallucinationMarker = "Versicherungsschein";

    private static readonly (string[] Stems, int Dimension)[] Concepts =
    [
        (["heizung", "therme"], 0),
        (["wartung", "inspektion", "reparatur"], 1),
        (["versicherung", "police"], 2),
        (["strom", "energie"], 3),
    ];

    private readonly ConcurrentQueue<StubRequest> _requests = new();

    /// <summary>false simuliert einen gestoppten Ollama-Dienst (Verbindung abgelehnt).</summary>
    public volatile bool Available = true;

    /// <summary>Kleiner als <see cref="Dimensions"/> simuliert ein unter gleichem Namen ersetztes Embedding-Modell.</summary>
    public volatile int EmbeddingLength = Dimensions;

    /// <summary>Wird vor jeder nicht-streamenden Chat-Antwort aufgerufen (z. B. um parallele Änderungen zu simulieren).</summary>
    public Func<string, Task>? OnChat { get; set; }

    public JsonObject? ClassificationResponse { get; set; }

    /// <summary>Verzögert nicht-streamende Chat-Antworten (simuliert ein zu langsames Modell bei erreichbarem Dienst).</summary>
    public TimeSpan ChatDelay { get; set; }

    public IReadOnlyList<StubRequest> Requests => [.. _requests];

    public int Count(string path) => _requests.Count(r => r.Path == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!Available) throw new HttpRequestException("Connection refused (Test-Stub)", new SocketException((int)SocketError.ConnectionRefused));
        var path = request.RequestUri!.AbsolutePath.Trim('/');
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) as JsonObject;
        _requests.Enqueue(new StubRequest(path, body?["model"]?.GetValue<string>(), body?.ToJsonString()));
        return path switch
        {
            "api/version" => Json(new JsonObject { ["version"] = "0.0.0-test" }),
            "api/tags" => Json(Tags()),
            "api/ps" => Json(new JsonObject { ["models"] = new JsonArray() }),
            "api/show" => Show(body?["model"]?.GetValue<string>()),
            "api/embed" => Embed(body!),
            "api/chat" when body?["stream"]?.GetValue<bool>() == true => Stream(),
            "api/chat" => await ChatAsync(body!, ct),
            _ => Error(HttpStatusCode.NotFound, "404 page not found"),
        };
    }

    /// <summary>Begriffsbasiertes Embedding: Synonyme (Heizung/Therme, Wartung/Inspektion) landen in derselben Dimension.</summary>
    public static float[] Embed(string text)
    {
        var vector = new float[Dimensions];
        foreach (Match match in WordPattern().Matches(text.ToLowerInvariant()))
        {
            var word = match.Value;
            var concept = false;
            foreach (var (stems, dimension) in Concepts)
            {
                if (!stems.Any(word.Contains)) continue;
                vector[dimension] = 1;
                concept = true;
            }
            if (!concept && word.Length >= 3) vector[16 + (int)(Fnv1A(word) % (Dimensions - 16))] += 0.15f;
        }
        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        if (norm == 0)
        {
            vector[Dimensions - 1] = 1;
            norm = 1;
        }
        for (var i = 0; i < vector.Length; i++) vector[i] /= norm;
        return vector;
    }

    private static JsonObject Tags() => new()
    {
        ["models"] = new JsonArray(
            Model(TextModel, "llama", "8B", 4_900_000_000),
            Model(EmbeddingModel, "bert", "0.3B", 600_000_000)),
    };

    private static JsonObject Model(string name, string family, string parameters, long size) => new()
    {
        ["name"] = name,
        ["model"] = name,
        ["size"] = size,
        ["modified_at"] = "2025-01-01T00:00:00Z",
        ["details"] = new JsonObject { ["family"] = family, ["parameter_size"] = parameters, ["quantization_level"] = "Q4_K_M" },
    };

    private static HttpResponseMessage Show(string? model) => model switch
    {
        TextModel => Json(new JsonObject
        {
            ["capabilities"] = new JsonArray("completion"),
            ["details"] = new JsonObject { ["family"] = "llama", ["parameter_size"] = "8B" },
            ["model_info"] = new JsonObject { ["llama.context_length"] = 32768 },
        }),
        EmbeddingModel => Json(new JsonObject
        {
            ["capabilities"] = new JsonArray("embedding"),
            ["details"] = new JsonObject { ["family"] = "bert", ["parameter_size"] = "0.3B" },
            ["model_info"] = new JsonObject { ["bert.context_length"] = 8192, ["bert.embedding_length"] = Dimensions },
        }),
        _ => Error(HttpStatusCode.NotFound, $"model '{model}' not found"),
    };

    private HttpResponseMessage Embed(JsonObject body)
    {
        if (body["model"]?.GetValue<string>() != EmbeddingModel) return Error(HttpStatusCode.NotFound, $"model '{body["model"]}' not found");
        var embeddings = new JsonArray();
        var length = EmbeddingLength;
        foreach (var input in body["input"]!.AsArray())
            embeddings.Add(new JsonArray([.. Embed(input!.GetValue<string>()).Take(length).Select(v => (JsonNode)JsonValue.Create(v))]));
        return Json(new JsonObject { ["model"] = EmbeddingModel, ["embeddings"] = embeddings });
    }

    private async Task<HttpResponseMessage> ChatAsync(JsonObject body, CancellationToken ct)
    {
        var prompt = string.Join("\n", body["messages"]!.AsArray().Select(m => m?["content"]?.GetValue<string>()));
        if (ChatDelay > TimeSpan.Zero) await Task.Delay(ChatDelay, ct);
        if (OnChat is { } hook) await hook(prompt);
        JsonObject result;
        if (ClassificationResponse is { } response)
        {
            result = (JsonObject)response.DeepClone();
        }
        else if (prompt.Contains(InvoiceMarker, StringComparison.Ordinal))
        {
            result = new JsonObject
            {
                ["title"] = "Rechnung Heizungswartung Schmidt",
                ["document_type"] = "handwerkerrechnung",
                ["category"] = "rechnungen",
                ["correspondent"] = "Heizungsbau Schmidt GmbH",
                ["document_date"] = "2024-03-05",
                ["invoice_date"] = "2024-03-05",
                ["due_date"] = "2024-03-19",
                ["invoice_number"] = InvoiceMarker,
                ["amount_gross"] = 238.00,
                ["labor_costs"] = 200.00,
                ["material_costs"] = 38.00,
                ["currency"] = "EUR",
                ["iban"] = "DE89 3704 0044 0532 0130 00",
                ["tags"] = new JsonArray("Heizung", "Wartung"),
                ["summary"] = "Rechnung über die Wartung der Gasheizung.",
                ["tax_relevant"] = true,
                ["tax_category"] = "handwerkerleistungen",
                ["tax_reason"] = "Arbeitskosten für Handwerkerleistungen im Haushalt.",
                ["tax_year"] = 2024,
                ["confidence"] = 0.92,
                ["uncertain_fields"] = new JsonArray(),
            };
        }
        else if (prompt.Contains(HallucinationMarker, StringComparison.Ordinal))
        {
            result = new JsonObject
            {
                ["title"] = "Versicherungsschein Hausrat",
                ["document_type"] = "versicherungspolice",
                ["category"] = "versicherungen",
                ["invoice_number"] = "XYZ-999",
                ["amount_gross"] = 999.99,
                ["payment_date"] = "2023-12-24",
                ["iban"] = "DE02 1203 0000 0000 2020 51",
                ["tags"] = new JsonArray("Versicherung"),
                ["confidence"] = 0.95,
                ["uncertain_fields"] = new JsonArray(),
            };
        }
        else
        {
            result = new JsonObject
            {
                ["title"] = "Allgemeines Schreiben",
                ["document_type"] = "sonstiges",
                ["category"] = "sonstiges",
                ["tags"] = new JsonArray(),
                ["confidence"] = 0.4,
                ["uncertain_fields"] = new JsonArray("document_type"),
            };
        }
        return Json(new JsonObject
        {
            ["model"] = body["model"]?.GetValue<string>(),
            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = result.ToJsonString() },
            ["done"] = true,
            ["done_reason"] = "stop",
            ["prompt_eval_count"] = prompt.Length / 4,
            ["eval_count"] = 120,
        });
    }

    private static HttpResponseMessage Stream()
    {
        var lines = new StringBuilder();
        foreach (var part in new[] { "Die Wartung der Gasheizung ", "kostete 238,00 € ", "[1]." })
            lines.AppendLine(new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = part }, ["done"] = false }.ToJsonString());
        lines.AppendLine(new JsonObject
        {
            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = string.Empty },
            ["done"] = true,
            ["done_reason"] = "stop",
            ["prompt_eval_count"] = 800,
            ["eval_count"] = 12,
        }.ToJsonString());
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(lines.ToString(), Encoding.UTF8, "application/x-ndjson") };
    }

    private static HttpResponseMessage Json(JsonNode node) =>
        new(HttpStatusCode.OK) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(HttpStatusCode status, string error) =>
        new(status) { Content = new StringContent(new JsonObject { ["error"] = error }.ToJsonString(), Encoding.UTF8, "application/json") };

    private static uint Fnv1A(string text)
    {
        var hash = 2166136261u;
        foreach (var c in text)
        {
            hash ^= c;
            hash *= 16777619u;
        }
        return hash;
    }

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex WordPattern();
}

public sealed record StubRequest(string Path, string? Model, string? Body);
