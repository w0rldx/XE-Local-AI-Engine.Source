namespace XE_Local_AI_Engine.Tests.Providers.OpenAICompat;

using System.Net;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>
///     Shared fixtures for external-provider tests: an in-memory registry and a recording transport, so the production
///     stack (endpoint guard → OpenAI adapter → reasoning rewriting) runs end to end and the REAL wire request is
///     inspected offline.
/// </summary>
internal static class ExternalProviderTestData
{
    public const string ConnectionId = "unsloth-box";
    public const string WireId = "unsloth/Qwen3.8-27B-GGUF";
    public const string ModelId = $"ext:{ConnectionId}/{WireId}";

    public static ExternalProviderConnectionDescriptor Connection(string? id = null,
        string baseUrl = "http://127.0.0.1:18099/v1",
        ExternalProviderLocality locality = ExternalProviderLocality.Local)
    {
        return new ExternalProviderConnectionDescriptor
        {
            Id = id ?? ConnectionId,
            DisplayName = "Unsloth box",
            BaseUrl = new Uri(baseUrl, UriKind.Absolute),
            Locality = locality,
            CloudGrants = ExternalProviderCloudGrants.None,
            Timeout = TimeSpan.FromMinutes(2)
        };
    }

    public static ExternalProviderModelDescriptor Model(bool supportsEffort = false,
        string? defaultEffort = null,
        int? contextLength = null,
        bool supportsTools = false,
        bool supportsVision = false,
        bool supportsReasoning = false,
        ExternalProviderApiSurface apiSurface = ExternalProviderApiSurface.ChatCompletions)
    {
        return new ExternalProviderModelDescriptor
        {
            ApiSurface = apiSurface,
            WireId = WireId,
            DisplayName = "Qwen3.8 27B",
            ContextLength = contextLength,
            SupportsTools = supportsTools,
            SupportsVision = supportsVision,
            SupportsReasoning = supportsReasoning,
            SupportsReasoningEffort = supportsEffort,
            DefaultReasoningEffort = defaultEffort
        };
    }
}

/// <summary>In-memory <see cref="IExternalProviderRegistry" />; the registry contract's only test double.</summary>
internal sealed class FakeExternalProviderRegistry : IExternalProviderRegistry
{
    private readonly Dictionary<string, string?> _apiKeys = new(StringComparer.Ordinal);
    private readonly List<ExternalProviderModelRegistration> _registrations = [];

    public int ResolveCallCount { get; private set; }

    /// <summary>
    ///     The generation every binding is stamped with. <see cref="Replace" /> bumps it, mirroring the real registry's
    ///     epoch, so a test can reconfigure a connection mid-invocation and the pin check sees a moved generation.
    /// </summary>
    public long Generation { get; private set; }

    public FakeExternalProviderRegistry Add(ExternalProviderConnectionDescriptor connection,
        ExternalProviderModelDescriptor model,
        string? apiKey = null)
    {
        _registrations.Add(new ExternalProviderModelRegistration
        {
            Connection = connection,
            Model = model
        });
        _apiKeys[connection.Id] = apiKey;
        return this;
    }

    public void Replace(ExternalProviderConnectionDescriptor connection,
        ExternalProviderModelDescriptor model,
        string? apiKey = null)
    {
        _registrations.Clear();
        _apiKeys.Clear();
        Generation++;
        _ = Add(connection, model, apiKey);
    }

    public Task<IReadOnlyList<ExternalProviderModelRegistration>> ListRegistrationsAsync(CancellationToken ct)
    {
        return Task.FromResult<IReadOnlyList<ExternalProviderModelRegistration>>([.. _registrations]);
    }

    public Task<ExternalProviderModelRegistration?> FindRegistrationAsync(string modelId, CancellationToken ct)
    {
        ResolveCallCount++;
        var canonical = ExternalModelId.Canonicalize(modelId);
        return Task.FromResult(_registrations.FirstOrDefault(registration =>
            string.Equals(registration.ModelId, canonical, StringComparison.Ordinal)));
    }

    public async Task<ExternalProviderBinding?> FindBindingAsync(string modelId, CancellationToken ct)
    {
        return (await FindTransportBindingAsync(modelId, ct))?.Binding;
    }

    public async Task<ExternalProviderTransportBinding?> FindTransportBindingAsync(string modelId, CancellationToken ct)
    {
        // Resolved through the same path a caller takes, so the endpoint and the key are always from one generation —
        // the property the production registry guarantees and these tests must not accidentally relax.
        if (await FindRegistrationAsync(modelId, ct) is not { } registration)
        {
            return null;
        }

        return new ExternalProviderTransportBinding
        {
            Binding = new ExternalProviderBinding
            {
                Generation = Generation,
                Registration = registration
            },
            ApiKey = _apiKeys.GetValueOrDefault(registration.Connection.Id)
        };
    }
}

/// <summary>One request as it actually left the process, captured after every production policy has run.</summary>
internal sealed class RecordedRequest
{
    public required Uri? Uri { get; init; }

    public required string? Body { get; init; }

    public required string? Authorization { get; init; }

    public required bool HasAuthorizationHeader { get; init; }
}

/// <summary>
///     Records outbound requests and replays canned responses. It hands out a FRESH handler per call because the
///     production chat client owns and disposes the transport it is given; the recorder itself outlives them.
/// </summary>
internal sealed class OpenAiWireRecorder
{
    private readonly List<RecordedRequest> _requests = [];
    private int _disposedHandlers;

    public int DisposedHandlers => Volatile.Read(ref _disposedHandlers);

    /// <summary>Produces the response for the n-th request (0-based), so a multi-turn exchange can be scripted.</summary>
    public Func<int, HttpResponseMessage> Responder { get; set; } = static _ => Completion("ok");

    public IReadOnlyList<RecordedRequest> Requests => _requests;

    public RecordedRequest LastRequest => _requests[^1];

    public HttpMessageHandler CreateHandler()
    {
        return new RecordingHandler(this);
    }

    /// <summary>A canned non-streaming chat completion, optionally carrying extra JSON inside the assistant message.</summary>
    public static HttpResponseMessage Completion(string content, string? extraMessageJson = null)
    {
        var extra = extraMessageJson is null ? string.Empty : "," + extraMessageJson;
        var payload = "{\"id\":\"c\",\"object\":\"chat.completion\",\"created\":0,\"model\":\"m\","
                      + $"\"choices\":[{{\"index\":0,\"message\":{{\"role\":\"assistant\",\"content\":{JsonString(content)}{extra}}},\"finish_reason\":\"stop\"}}]}}";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
    }

    /// <summary>A canned Responses reply carrying one assistant message.</summary>
    public static HttpResponseMessage ResponsesResult(string text, bool streaming = false)
    {
        var payload = "{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":0,\"status\":\"completed\",\"model\":\"m\","
                      + "\"output\":[{\"type\":\"message\",\"id\":\"msg_1\",\"status\":\"completed\",\"role\":\"assistant\","
                      + $"\"content\":[{{\"type\":\"output_text\",\"text\":{JsonString(text)},\"annotations\":[]}}]}}]}}";
        if (streaming)
        {
            payload = "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"sequence_number\":1,"
                      + $"\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":{JsonString(text)}}}\n\n"
                      + "event: response.completed\ndata: {\"type\":\"response.completed\",\"sequence_number\":2,\"response\":" + payload + "}\n\n";
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, streaming ? "text/event-stream" : "application/json")
        };
    }

    /// <summary>A canned SSE stream built from raw delta JSON fragments, terminated the way a real server terminates it.</summary>
    public static HttpResponseMessage Stream(params string[] deltaJson)
    {
        var builder = new StringBuilder();
        foreach (var delta in deltaJson)
        {
            _ = builder.Append("data: {\"id\":\"c\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",")
                       .Append("\"choices\":[{\"index\":0,\"delta\":")
                       .Append(delta)
                       .Append("}]}\n\n");
        }

        _ = builder.Append("data: [DONE]\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(builder.ToString(), Encoding.UTF8, "text/event-stream")
        };
    }

    private static string JsonString(string value)
    {
        return JsonSerializer.Serialize(value);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly OpenAiWireRecorder _recorder;

        public RecordingHandler(OpenAiWireRecorder recorder)
        {
            _recorder = recorder;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _ = Interlocked.Increment(ref _recorder._disposedHandlers);
            }

            base.Dispose(disposing);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            int index;
            lock (_recorder._requests)
            {
                index = _recorder._requests.Count;
                _recorder._requests.Add(new RecordedRequest
                {
                    Uri = request.RequestUri,
                    Body = body,
                    Authorization = request.Headers.Authorization?.ToString(),
                    HasAuthorizationHeader = request.Headers.Contains("Authorization")
                });
            }

            return _recorder.Responder(index);
        }
    }
}
