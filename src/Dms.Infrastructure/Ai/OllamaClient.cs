using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dms.Infrastructure.Settings;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Ai;

public sealed record OllamaStatus(bool Available, string? Version, string? Error, string BaseUrl, DateTimeOffset CheckedAt);

public sealed record OllamaModel(string Name, long SizeBytes, string? Family, string? ParameterSize, string? Quantization, DateTimeOffset? ModifiedAt);

public sealed record OllamaModelDetails(
    string Name,
    IReadOnlyList<string> Capabilities,
    int? ContextLength,
    int? EmbeddingLength,
    string? Family,
    string? ParameterSize,
    long SizeBytes)
{
    public bool SupportsVision => Capabilities.Contains("vision");
    public bool SupportsThinking => Capabilities.Contains("thinking");
    public bool SupportsEmbedding => Capabilities.Contains("embedding");
    public bool SupportsCompletion => Capabilities.Contains("completion") || (Capabilities.Count == 0 && !Name.Contains("embed", StringComparison.OrdinalIgnoreCase));

    /// <summary>Parametergröße in Milliarden (z. B. "8.2B" → 8.2), sofern bekannt.</summary>
    public double? ParameterBillions
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ParameterSize)) return null;
            var text = ParameterSize.Trim().ToUpperInvariant();
            var factor = text.EndsWith('M') ? 0.001 : 1.0;
            text = text.TrimEnd('B', 'M');
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value * factor : null;
        }
    }
}

public sealed record OllamaRunningModel(string Name, long SizeBytes, long SizeVram, DateTimeOffset? ExpiresAt);

public sealed record ChatMessage(string Role, string Content, IReadOnlyList<string>? Images = null);

public sealed record ChatRequest(string Model, IReadOnlyList<ChatMessage> Messages)
{
    /// <summary>JSON-Schema für strukturierte Ausgaben (Ollama-Parameter <c>format</c>).</summary>
    public JsonNode? Format { get; init; }
    public int? ContextWindow { get; init; }
    public double Temperature { get; init; }
    public int? MaxTokens { get; init; }
}

public sealed record ChatResult(string Content, string? DoneReason, int? PromptTokens, int? EvalTokens, long DurationMs, string Model)
{
    public bool Truncated => DoneReason == "length";
}

public sealed record ChatChunk(string? Delta, bool Done, string? DoneReason = null, int? PromptTokens = null, int? EvalTokens = null);

public sealed record PullProgress(string Status, long? Total, long? Completed, string? Digest)
{
    public int? Percent => Total is > 0 && Completed is not null ? (int)Math.Clamp(Completed.Value * 100 / Total.Value, 0, 100) : null;
}

public class OllamaException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Ollama ist nicht erreichbar (Verbindung, Zeitüberschreitung, Dienst startet noch).</summary>
public sealed class OllamaUnavailableException(string message, Exception? inner = null) : OllamaException(message, inner);

/// <summary>
/// Ollama ist erreichbar, das Modell hat aber nicht innerhalb des Zeitlimits je Anfrage geantwortet. Zählt anders als
/// <see cref="OllamaUnavailableException"/> als Fehlversuch – sonst blockierte ein zu großes Dokument die KI-Warteschlange endlos.
/// </summary>
public sealed class OllamaTimeoutException(string message, Exception? inner = null) : OllamaException(message, inner);

/// <summary>Das angeforderte Modell ist in Ollama nicht installiert.</summary>
public sealed class OllamaModelMissingException(string model) : OllamaException($"Das Modell \"{model}\" ist in Ollama nicht installiert.")
{
    public string Model { get; } = model;
}

/// <summary>
/// Schlanker Client für die lokale Ollama-API. Die Basis-URL, Zeitlimits und Modellprofile werden bei jeder Anfrage
/// aus den aktuellen Einstellungen gelesen, sodass Änderungen in der Weboberfläche sofort wirken. Die Anzahl paralleler
/// Anfragen je Prozess wird über <see cref="OllamaSettings.MaxConcurrentRequests"/> begrenzt.
/// </summary>
public sealed class OllamaClient(IHttpClientFactory httpFactory, SettingsService settingsService, TimeProvider time, ILogger<OllamaClient> logger)
{
    public const string HttpClientName = "ollama";
    private static readonly TimeSpan StatusCacheDuration = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DetailsCacheDuration = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly DynamicGate _gate = new();
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, (OllamaModelDetails Details, DateTimeOffset At)> _details = new(StringComparer.OrdinalIgnoreCase);
    private OllamaStatus? _status;

    public int ActiveRequests => _gate.Active;

    public async Task<OllamaStatus> GetStatusAsync(bool refresh = false, CancellationToken ct = default)
    {
        var settings = (await settingsService.GetAsync(ct)).Ollama;
        var baseUrl = NormalizeBaseUrl(settings.BaseUrl);
        var cached = _status;
        if (!refresh && cached is not null && cached.BaseUrl == baseUrl && time.GetUtcNow() - cached.CheckedAt < StatusCacheDuration)
            return cached;

        var status = await ProbeAsync(baseUrl, ct);
        if (cached?.Available != status.Available)
        {
            if (status.Available) logger.LogInformation("Ollama {Version} ist erreichbar ({Url}).", status.Version, baseUrl);
            else logger.LogWarning("Ollama ist nicht erreichbar: {Error}", status.Error);
        }
        _status = status;
        return status;
    }

    /// <summary>Prüft eine beliebige Ollama-Adresse (z. B. eine noch nicht gespeicherte Eingabe im Einstellungsformular).</summary>
    public async Task<OllamaStatus> ProbeAsync(string baseUrl, CancellationToken ct = default)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var client = CreateClient();
            using var response = await client.GetAsync(new Uri(new Uri(baseUrl), "api/version"), timeout.Token);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonObject>(Json, timeout.Token);
            return new OllamaStatus(true, json?["version"]?.GetValue<string>(), null, baseUrl, time.GetUtcNow());
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or UriFormatException or ArgumentException && !ct.IsCancellationRequested)
        {
            return new OllamaStatus(false, null, DescribeConnectionError(ex, baseUrl), baseUrl, time.GetUtcNow());
        }
    }

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default) => (await GetStatusAsync(false, ct)).Available;

    public async Task<IReadOnlyList<OllamaModel>> ListModelsAsync(CancellationToken ct = default)
    {
        var json = await SendJsonAsync(HttpMethod.Get, "api/tags", null, TimeSpan.FromSeconds(15), ct);
        var models = new List<OllamaModel>();
        foreach (var node in json?["models"]?.AsArray() ?? [])
        {
            if (node is null) continue;
            var details = node["details"];
            models.Add(new OllamaModel(
                node["name"]?.GetValue<string>() ?? node["model"]?.GetValue<string>() ?? "?",
                node["size"]?.GetValue<long>() ?? 0,
                details?["family"]?.GetValue<string>(),
                details?["parameter_size"]?.GetValue<string>(),
                details?["quantization_level"]?.GetValue<string>(),
                DateTimeOffset.TryParse(node["modified_at"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var modified) ? modified : null));
        }
        return models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Liefert Fähigkeiten (vision, thinking, embedding …) und Kontextlänge eines Modells; Ergebnis wird zwischengespeichert.</summary>
    public async Task<OllamaModelDetails> ShowAsync(string model, CancellationToken ct = default)
    {
        lock (_cacheLock)
        {
            if (_details.TryGetValue(model, out var entry) && time.GetUtcNow() - entry.At < DetailsCacheDuration) return entry.Details;
        }
        var json = await SendJsonAsync(HttpMethod.Post, "api/show", new JsonObject { ["model"] = model }, TimeSpan.FromSeconds(30), ct, model);
        var capabilities = (json?["capabilities"]?.AsArray() ?? []).Select(c => c?.GetValue<string>()).OfType<string>().ToList();
        int? contextLength = null, embeddingLength = null;
        if (json?["model_info"] is JsonObject info)
        {
            foreach (var (key, value) in info)
            {
                if (value is not JsonValue v || !v.TryGetValue<long>(out var number)) continue;
                if (key.EndsWith(".context_length", StringComparison.Ordinal)) contextLength = (int)Math.Min(int.MaxValue, number);
                else if (key.EndsWith(".embedding_length", StringComparison.Ordinal)) embeddingLength = (int)Math.Min(int.MaxValue, number);
            }
        }
        var details = new OllamaModelDetails(model, capabilities, contextLength, embeddingLength,
            json?["details"]?["family"]?.GetValue<string>(), json?["details"]?["parameter_size"]?.GetValue<string>(), 0);
        lock (_cacheLock) _details[model] = (details, time.GetUtcNow());
        return details;
    }

    /// <summary>Alle installierten Modelle inklusive Fähigkeiten.</summary>
    public async Task<IReadOnlyList<OllamaModelDetails>> ListModelDetailsAsync(CancellationToken ct = default)
    {
        var models = await ListModelsAsync(ct);
        var result = new List<OllamaModelDetails>(models.Count);
        foreach (var model in models)
        {
            try
            {
                var details = await ShowAsync(model.Name, ct);
                result.Add(details with { SizeBytes = model.SizeBytes, Family = details.Family ?? model.Family, ParameterSize = details.ParameterSize ?? model.ParameterSize });
            }
            catch (OllamaException ex)
            {
                logger.LogDebug("Modellinformationen für {Model} nicht abrufbar: {Message}", model.Name, ex.Message);
                result.Add(new OllamaModelDetails(model.Name, [], null, null, model.Family, model.ParameterSize, model.SizeBytes));
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<OllamaRunningModel>> ListRunningAsync(CancellationToken ct = default)
    {
        var json = await SendJsonAsync(HttpMethod.Get, "api/ps", null, TimeSpan.FromSeconds(10), ct);
        return (json?["models"]?.AsArray() ?? [])
            .OfType<JsonNode>()
            .Select(n => new OllamaRunningModel(
                n["name"]?.GetValue<string>() ?? "?",
                n["size"]?.GetValue<long>() ?? 0,
                n["size_vram"]?.GetValue<long>() ?? 0,
                DateTimeOffset.TryParse(n["expires_at"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) ? e : null))
            .ToList();
    }

    /// <summary>Nicht-streamende Chat-Anfrage (z. B. strukturierte Klassifizierung).</summary>
    public async Task<ChatResult> ChatAsync(ChatRequest request, CancellationToken ct = default)
    {
        var settings = (await settingsService.GetAsync(ct)).Ollama;
        var body = await BuildChatBodyAsync(request, settings, stream: false, ct);
        var watch = Stopwatch.StartNew();
        using var lease = await _gate.EnterAsync(settings.MaxConcurrentRequests, ct);
        var json = await SendJsonAsync(HttpMethod.Post, "api/chat", body, TimeSpan.FromSeconds(Math.Max(10, settings.RequestTimeoutSeconds)), ct, request.Model, modelRequest: true);
        var content = json?["message"]?["content"]?.GetValue<string>()
            ?? throw new OllamaException("Ollama lieferte keine gültige Modellantwort.");
        return new ChatResult(content, json?["done_reason"]?.GetValue<string>(), Int(json?["prompt_eval_count"]), Int(json?["eval_count"]),
            watch.ElapsedMilliseconds, request.Model);
    }

    /// <summary>Streamende Chat-Anfrage; liefert Textfragmente, zuletzt einen Abschluss-Chunk mit Statistik.</summary>
    public async IAsyncEnumerable<ChatChunk> ChatStreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var settings = (await settingsService.GetAsync(ct)).Ollama;
        var body = await BuildChatBodyAsync(request, settings, stream: true, ct);
        using var lease = await _gate.EnterAsync(settings.MaxConcurrentRequests, ct);
        var limit = TimeSpan.FromSeconds(Math.Max(10, settings.RequestTimeoutSeconds));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        using var client = CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, await UrlAsync("api/chat", ct))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw await ModelTimeoutAsync(request.Model, limit, ex, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            MarkUnavailable(ex);
            throw new OllamaUnavailableException(DescribeConnectionError(ex, NormalizeBaseUrl(settings.BaseUrl)), ex);
        }
        using (response)
        {
            await EnsureSuccessAsync(response, request.Model, timeout.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(timeout.Token);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw await ModelTimeoutAsync(request.Model, limit, ex, ct);
                }
                if (line is null) yield break;
                if (line.Length == 0) continue;
                var node = JsonNode.Parse(line);
                if (node?["error"]?.GetValue<string>() is { } error) throw new OllamaException(error);
                var delta = node?["message"]?["content"]?.GetValue<string>();
                var done = node?["done"]?.GetValue<bool>() ?? false;
                if (done)
                {
                    yield return new ChatChunk(delta, true, node?["done_reason"]?.GetValue<string>(), Int(node?["prompt_eval_count"]), Int(node?["eval_count"]));
                    yield break;
                }
                if (!string.IsNullOrEmpty(delta)) yield return new ChatChunk(delta, false);
            }
        }
    }

    /// <summary>Berechnet Embeddings für mehrere Texte (Ollama /api/embed, Kürzung auf die Modellkontextlänge).</summary>
    public async Task<float[][]> EmbedAsync(string model, IReadOnlyList<string> inputs, CancellationToken ct = default)
    {
        if (inputs.Count == 0) return [];
        var settings = (await settingsService.GetAsync(ct)).Ollama;
        var input = new JsonArray();
        foreach (var text in inputs) input.Add(text);
        var body = new JsonObject { ["model"] = model, ["input"] = input, ["truncate"] = true, ["keep_alive"] = KeepAliveFor(model, settings) };
        using var lease = await _gate.EnterAsync(settings.MaxConcurrentRequests, ct);
        var json = await SendJsonAsync(HttpMethod.Post, "api/embed", body, TimeSpan.FromSeconds(Math.Max(10, settings.RequestTimeoutSeconds)), ct, model, modelRequest: true);
        var embeddings = json?["embeddings"]?.AsArray() ?? throw new OllamaException("Ollama lieferte keine Embeddings.");
        var result = new float[embeddings.Count][];
        for (var i = 0; i < embeddings.Count; i++)
        {
            var vector = embeddings[i]!.AsArray();
            var values = new float[vector.Count];
            for (var j = 0; j < vector.Count; j++) values[j] = (float)vector[j]!.GetValue<double>();
            result[i] = values;
        }
        if (result.Length != inputs.Count) throw new OllamaException($"Ollama lieferte {result.Length} statt {inputs.Count} Embeddings.");
        return result;
    }

    /// <summary>Lädt ein Modell herunter (nur nach ausdrücklicher Bestätigung in der Oberfläche aufrufen).</summary>
    public async Task PullAsync(string model, IProgress<PullProgress>? progress, CancellationToken ct = default)
    {
        using var client = CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, await UrlAsync("api/pull", ct))
        {
            Content = new StringContent(new JsonObject { ["model"] = model, ["stream"] = true }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(response, null, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            var node = JsonNode.Parse(line);
            if (node?["error"]?.GetValue<string>() is { } error) throw new OllamaException(error);
            var status = node?["status"]?.GetValue<string>() ?? string.Empty;
            progress?.Report(new PullProgress(status, node?["total"]?.GetValue<long>(), node?["completed"]?.GetValue<long>(), node?["digest"]?.GetValue<string>()));
            if (status == "success") break;
        }
        lock (_cacheLock) _details.Remove(model);
    }

    public void InvalidateCaches()
    {
        lock (_cacheLock) _details.Clear();
        _status = null;
    }

    private async Task<JsonObject> BuildChatBodyAsync(ChatRequest request, OllamaSettings settings, bool stream, CancellationToken ct)
    {
        var messages = new JsonArray();
        foreach (var m in request.Messages)
        {
            var item = new JsonObject { ["role"] = m.Role, ["content"] = m.Content };
            if (m.Images is { Count: > 0 })
            {
                var images = new JsonArray();
                foreach (var image in m.Images) images.Add(image);
                item["images"] = images;
            }
            messages.Add(item);
        }
        var profile = settings.ProfileFor(request.Model);
        var options = new JsonObject
        {
            ["temperature"] = request.Temperature,
            ["num_ctx"] = request.ContextWindow ?? profile?.ContextWindow ?? settings.ContextWindow,
        };
        if (profile?.Threads is > 0) options["num_thread"] = profile.Threads;
        if (profile?.GpuLayers is >= 0) options["num_gpu"] = profile.GpuLayers;
        if (request.MaxTokens is > 0) options["num_predict"] = request.MaxTokens;
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = messages,
            ["stream"] = stream,
            ["options"] = options,
            ["keep_alive"] = KeepAliveFor(request.Model, settings),
        };
        if (request.Format is not null) body["format"] = request.Format.DeepClone();
        try
        {
            // Denkende Modelle (z. B. qwen3) antworten ohne "Thinking" deutlich schneller; die Option ist nur bei Unterstützung erlaubt.
            if ((await ShowAsync(request.Model, ct)).SupportsThinking) body["think"] = false;
        }
        catch (OllamaModelMissingException)
        {
            throw;
        }
        catch (OllamaException)
        {
        }
        return body;
    }

    private static JsonNode KeepAliveFor(string model, OllamaSettings settings)
    {
        var value = settings.ProfileFor(model)?.KeepAlive ?? settings.KeepAlive;
        if (string.IsNullOrWhiteSpace(value)) return "5m";
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ? JsonValue.Create(seconds) : JsonValue.Create(value.Trim())!;
    }

    private async Task<JsonObject?> SendJsonAsync(HttpMethod method, string path, JsonObject? body, TimeSpan timeoutAfter, CancellationToken ct,
        string? model = null, bool modelRequest = false)
    {
        var url = await UrlAsync(path, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutAfter);
        using var client = CreateClient();
        using var message = new HttpRequestMessage(method, url);
        if (body is not null) message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        try
        {
            using var response = await client.SendAsync(message, timeout.Token);
            await EnsureSuccessAsync(response, model, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (OperationCanceledException ex) when (modelRequest && timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw await ModelTimeoutAsync(model, timeoutAfter, ex, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            MarkUnavailable(ex);
            var reason = ex is OperationCanceledException
                ? $"Ollama hat nicht innerhalb von {timeoutAfter.TotalSeconds:0} Sekunden geantwortet."
                : DescribeConnectionError(ex, url.GetLeftPart(UriPartial.Authority));
            throw new OllamaUnavailableException(reason, ex);
        }
        catch (JsonException ex)
        {
            throw new OllamaException("Ollama lieferte eine ungültige Antwort.", ex);
        }
    }

    /// <summary>
    /// Eine Modellanfrage lief ins Zeitlimit. Antwortet der Dienst selbst noch, war das Modell zu langsam (Fehlversuch);
    /// sonst ist Ollama ausgefallen oder hängt (der Job wartet dann, ohne einen Versuch zu verbrauchen).
    /// </summary>
    private async Task<OllamaException> ModelTimeoutAsync(string? model, TimeSpan limit, Exception inner, CancellationToken ct)
    {
        var status = await GetStatusAsync(refresh: true, ct);
        if (!status.Available)
            return new OllamaUnavailableException(status.Error ?? $"Ollama hat nicht innerhalb von {limit.TotalSeconds:0} Sekunden geantwortet.", inner);
        return new OllamaTimeoutException($"Das Modell {model} hat nicht innerhalb von {limit.TotalSeconds:0} Sekunden geantwortet. "
            + "Bei langsamer Hardware unter Einstellungen → Allgemein → Ollama-Verbindung das Zeitlimit je Anfrage erhöhen oder ein kleineres Modell wählen.", inner);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string? model, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var text = await response.Content.ReadAsStringAsync(ct);
        string? error = null;
        try { error = JsonNode.Parse(text)?["error"]?.GetValue<string>(); } catch (JsonException) { }
        error ??= text.Length > 300 ? text[..300] : text;
        if (response.StatusCode == HttpStatusCode.NotFound && model is not null && error.Contains("not found", StringComparison.OrdinalIgnoreCase))
            throw new OllamaModelMissingException(model);
        if (response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
            throw new OllamaUnavailableException($"Ollama ist ausgelastet oder nicht bereit (HTTP {(int)response.StatusCode}): {error}");
        throw new OllamaException($"Ollama antwortete mit HTTP {(int)response.StatusCode}: {error}");
    }

    private void MarkUnavailable(Exception ex)
    {
        var current = _status;
        if (current is null) return;
        _status = current with { Available = false, Error = ex.Message, CheckedAt = time.GetUtcNow() };
    }

    private async Task<Uri> UrlAsync(string path, CancellationToken ct)
    {
        var settings = (await settingsService.GetAsync(ct)).Ollama;
        return new Uri(new Uri(NormalizeBaseUrl(settings.BaseUrl)), path);
    }

    private HttpClient CreateClient()
    {
        var client = httpFactory.CreateClient(HttpClientName);
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    public static string NormalizeBaseUrl(string? baseUrl)
    {
        var value = string.IsNullOrWhiteSpace(baseUrl) ? "http://127.0.0.1:11434" : baseUrl.Trim();
        if (!value.Contains("://", StringComparison.Ordinal)) value = "http://" + value;
        return value.TrimEnd('/') + "/";
    }

    private static string DescribeConnectionError(Exception ex, string baseUrl) => ex switch
    {
        OperationCanceledException => $"Ollama unter {baseUrl} antwortet nicht (Zeitüberschreitung).",
        UriFormatException => $"Die Ollama-Adresse \"{baseUrl}\" ist ungültig.",
        HttpRequestException { StatusCode: not null } http => $"Ollama unter {baseUrl} antwortete mit HTTP {(int)http.StatusCode.Value}.",
        _ => $"Ollama unter {baseUrl} ist nicht erreichbar ({ex.GetBaseException().Message}).",
    };

    private static int? Int(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? (int)Math.Min(int.MaxValue, number) : null;
}

/// <summary>Semaphore mit zur Laufzeit änderbarem Limit (FIFO).</summary>
internal sealed class DynamicGate
{
    private readonly Lock _lock = new();
    private readonly LinkedList<TaskCompletionSource> _waiters = new();
    private int _active;
    private int _limit = 1;

    public int Active { get { lock (_lock) return _active; } }

    public async Task<IDisposable> EnterAsync(int limit, CancellationToken ct)
    {
        TaskCompletionSource waiter;
        LinkedListNode<TaskCompletionSource> node;
        lock (_lock)
        {
            _limit = Math.Max(1, limit);
            if (_active < _limit)
            {
                _active++;
                return new Releaser(this);
            }
            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            node = _waiters.AddLast(waiter);
        }
        await using (ct.Register(() =>
        {
            lock (_lock)
            {
                if (node.List is null) return;
                _waiters.Remove(node);
            }
            waiter.TrySetCanceled(ct);
        }))
        {
            await waiter.Task;
        }
        return new Releaser(this);
    }

    private void Release()
    {
        lock (_lock)
        {
            _active--;
            while (_active < _limit && _waiters.First is { } first)
            {
                _waiters.RemoveFirst();
                _active++;
                first.Value.TrySetResult();
            }
        }
    }

    private sealed class Releaser(DynamicGate gate) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) gate.Release();
        }
    }
}
