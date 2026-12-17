namespace XE_Local_AI_Engine.Tests.Integration;

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.CloudProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>A real host whose engine serves the given GGUF keys from a fake llama-server child.</summary>
/// <remarks>
///     The product engine and <see cref="RuntimeChatClient" /> replace the fixture's gateway stand-in; the GGUF registry is a
///     substitute holding the keys, and the supervisor's hybrid attach points each key at the fake gateway. With a data root,
///     node settings and the database live there, so a second host on the same root starts on the first one's data.
/// </remarks>
internal sealed class EngineRuntimeTestHost : IAsyncDisposable
{
    private readonly ConcurrentQueue<LogRecord> _logs;

    private EngineRuntimeTestHost(FakeOpenAiGatewayServer gateway, IGgufModelStore store, TestServerWebAppFactory factory, ConcurrentQueue<LogRecord> logs)
    {
        Gateway = gateway;
        Store = store;
        Factory = factory;
        _logs = logs;
    }

    public FakeOpenAiGatewayServer Gateway { get; }

    public IGgufModelStore Store { get; }

    public TestServerWebAppFactory Factory { get; }

    public static Task<EngineRuntimeTestHost> StartAsync(IReadOnlyList<string> keys, IReadOnlyDictionary<string, string?> configuration)
    {
        return StartAsync(keys, configure: null, configuration);
    }

    public static async Task<EngineRuntimeTestHost> StartAsync(IReadOnlyList<string> keys,
        Action<IServiceCollection>? configure = null,
        IReadOnlyDictionary<string, string?>? configuration = null,
        string? dataRoot = null,
        FakeOpenAiGatewayOptions? gatewayOptions = null)
    {
        var gateway = await FakeOpenAiGatewayServer.StartAsync(gatewayOptions ?? FakeGatewayLocalModelProvider.DefaultOptions());
        var store = CreateStore(keys);
        // Ordinal, as the GGUF registry compares keys: a case variant must miss the attach map as it misses the store.
        var endpoints = keys.ToDictionary(static key => key, _ => gateway.BaseAddress, StringComparer.Ordinal);
        var logs = new ConcurrentQueue<LogRecord>();
        var overlay = new Dictionary<string, string?>(configuration ?? new Dictionary<string, string?>(), StringComparer.Ordinal);
        if (dataRoot is not null)
        {
            overlay["ConnectionStrings:node-sqlite"] = $"Data Source={Path.Combine(dataRoot, "node.sqlite")}";
            overlay["NodeData:Directory"] = NodeDataPath(dataRoot);
        }

#pragma warning disable CA2000 // The host owns it.
        var factory = new TestServerWebAppFactory
        {
            AdditionalConfiguration = overlay,
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<ILocalModelProvider>();
                services.AddSingleton<ILocalModelProvider, EngineRuntimeModelProvider>();
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(sp => new RuntimeChatClient(sp.GetRequiredService<IActiveCloudChatClientFactory>(),
                    sp.GetRequiredService<ModelRoutingLocalChatClient>,
                    sp.GetRequiredService<ICloudEgressAuthorizer>(),
                    sp.GetRequiredService<IModelTrustResolver>()));
                services.RemoveAll<IGgufModelStore>();
                services.AddSingleton(store);
                services.RemoveAll<LlamaServerExternalEndpointOptions>();
                services.AddSingleton(new LlamaServerExternalEndpointOptions
                {
                    ChatEndpointsByModel = endpoints,
                    EmbeddingEndpointsByModel = endpoints
                });
                if (dataRoot is not null)
                {
                    services.RemoveAll<INodeDataDirectory>();
                    services.AddSingleton<INodeDataDirectory>(new FakeNodeDataDirectory(NodeDataPath(dataRoot)));
                }

                configure?.Invoke(services);
            }
        };
#pragma warning restore CA2000
        _ = factory.Services;
        return new EngineRuntimeTestHost(gateway, store, factory, logs);
    }

    /// <summary>A fresh data root for hosts that share their data; the caller deletes it.</summary>
    public static string CreateDataRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "xe-engine-kept-data", Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(NodeDataPath(root));
        return root;
    }

    public static string NodeDataPath(string dataRoot)
    {
        return Path.Combine(dataRoot, "node-data");
    }

    /// <summary>A logger for a service the test builds itself; its lines are read back through <see cref="LogLines" />.</summary>
    /// <remarks>Injected directly: a line read through the host's logger factory passes the shared Serilog pipeline and is not reliably this host's.</remarks>
    public ILogger<T> CreateRecordingLogger<T>()
    {
        return new RecordingLogger<T>(_logs);
    }

    /// <summary>Every line the recording loggers wrote at <paramref name="minimum" /> or above, message and exception message joined.</summary>
    public IReadOnlyList<string> LogLines(LogLevel minimum = LogLevel.Trace)
    {
        return [.. _logs.Where(record => record.Level >= minimum).Select(static record => record.Text)];
    }

    public IReadOnlyList<FakeOpenAiGatewayRequest> ChatRequests()
    {
        return [.. Gateway.RecordedRequests.Where(static request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal))];
    }

    public async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string uri, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, uri)
        {
            Content = content
        };
        Factory.AddNodeBearerToken(request);
        request.Headers.Add("Origin", "http://localhost");
        return await client.SendAsync(request);
    }

    public async Task<JsonDocument> GetJsonAsync(HttpClient client, string uri)
    {
        using var response = await SendAsync(client, HttpMethod.Get, uri);
        var body = await response.Content.ReadAsStringAsync();
        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode, body);
        return JsonDocument.Parse(body);
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await Gateway.DisposeAsync();
    }

    // The GGUF registry, keyed exactly as the real one (ordinal); every key is a tool-capable chat GGUF with no file.
    private static IGgufModelStore CreateStore(IReadOnlyList<string> keys)
    {
        var store = Substitute.For<IGgufModelStore>();
        IReadOnlyList<LocalModelDescriptor> descriptors =
        [
            .. keys.Select(static key => new LocalModelDescriptor
            {
                ModelName = key,
                ProviderName = RuntimeIds.LlamaCpp,
                IsAvailable = true,
                SizeBytes = 1024,
                ModifiedAt = null,
                MaxContextTokens = 32768,
                IsToolCapable = true,
                Capabilities = ["completion", "tools"]
            })
        ];
        _ = store.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns(descriptors);
        _ = store.ReadInstalledModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                 .Returns(call => descriptors.FirstOrDefault(entry => entry.ModelName == call.ArgAt<string>(0)));
        _ = store.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                 .Returns(call => keys.Contains(call.ArgAt<string>(0), StringComparer.Ordinal));
        _ = store.ResolveModelFootprintFactsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((GgufModelFootprintFacts?)null);
        return store;
    }

    private sealed class LogRecord
    {
        public required LogLevel Level { get; init; }

        public required string Text { get; init; }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<LogRecord> _records;

        public RecordingLogger(ConcurrentQueue<LogRecord> records)
        {
            _records = records;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _records.Enqueue(new LogRecord
            {
                Level = logLevel,
                Text = exception is null ? formatter(state, exception) : $"{formatter(state, exception)} {exception.Message}"
            });
        }
    }
}
