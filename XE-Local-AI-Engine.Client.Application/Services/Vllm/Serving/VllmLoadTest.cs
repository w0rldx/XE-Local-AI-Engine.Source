namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using static VllmActionRefusal;

/// <summary>
///     The per-node load test that decides whether a downloaded model is offered (ADR 0025 §4): direct requests over the
///     server's socket for each declared capability, recorded under the verification key the model ran with.
/// </summary>
/// <remarks>
///     It holds a coordinator lease (so the server stays up and no GPU wait stops it) and the model lock (so no download,
///     delete or second verify interleaves) for the whole run. The budget step never fails the test: a 400 or an unproven
///     bound only leaves the budget unoffered. The server stays up afterwards; its idle timeout applies.
/// </remarks>
public sealed class VllmLoadTest : IDisposable
{
    /// <summary>The thinking budget the budget step asks for, and the slack the bound allows over it.</summary>
    internal const int BudgetTokens = 64;

    internal const int BudgetSlackTokens = 16;

    /// <summary>A 64×64 solid-colour PNG, sent as a <c>data:</c> URI: the only image form the managed server accepts.</summary>
    internal const string FixturePngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAAAT0lEQVR42u3PQQkAAAgEsIty/dMYyQi+hcEKLNO+FgEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQGBywI6LQEAwyG+sAAAAABJRU5ErkJggg==";

    private const string ToolName = "get_weather";

    private const string NoLongerAdded = "The model is no longer added.";

    private const string ModelLockBusy = "A download, verification or delete of this model is running.";

    internal const string AlreadyRunning = "A verification of this model is already running.";

    internal const string OtherModelBusy = "The load test did not run: the vLLM server is serving another model for a turn. Verify again when it finishes.";

    // The host is never resolved: the connect callback dials the lease's generation.
    private static readonly Uri BaseAddress = new("http://localhost/v1/");

    private readonly VllmServerCoordinator _coordinator;
    private readonly ConcurrentDictionary<string, bool> _inFlight = new(StringComparer.Ordinal);
    private readonly ILogger<VllmLoadTest> _logger;
    private readonly VllmModelStore _models;
    private readonly CancellationTokenSource _shutdown = new();

    public VllmLoadTest(VllmServerCoordinator coordinator, VllmModelStore models, ILogger<VllmLoadTest> logger)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(logger);
        _coordinator = coordinator;
        _models = models;
        _logger = logger;
    }

    /// <summary>How long one request may take; a test seam, so an unanswered request is shown without waiting minutes.</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The catalog ids whose load test is running.</summary>
    public IReadOnlyCollection<string> Verifying => [.. _inFlight.Keys];

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    /// <summary>Starts the load test detached (a cold start takes minutes); the card follows it on the status route.</summary>
    /// <remarks>
    ///     <see cref="VllmActionOutcome.NotFound" /> for an unknown id: an added model can be deleted after the route found it,
    ///     or during either probe, so it is decided after them and again under the model lock.
    /// </remarks>
    public async Task<VllmActionResult> StartAsync(string modelId, CancellationToken ct)
    {
        // Both probes answer null for an unknown id without probing.
        var tooLarge = await _models.FitRefusalAsync(modelId, ct);
        var key = tooLarge is null ? await _models.CurrentVerificationKeyAsync(modelId, ct) : null;
        if (_models.FindEntry(modelId) is null)
        {
            return Refused(VllmActionOutcome.NotFound, NoLongerAdded);
        }

        if (tooLarge is not null)
        {
            return Refused(VllmActionOutcome.Unsupported, tooLarge);
        }

        // The key's probe rescans the files, so a missing model says why after it.
        if (key is null)
        {
            return Refused(VllmActionOutcome.Failed,
                _models.InvalidReasonOrNull(modelId) ??
                _models.MissingReasonOrNull(modelId) ?? "The model is not downloaded, or the vLLM runtime is not ready. Download it and install the runtime first.");
        }

        // Refused before it is accepted: the detached run could only end busy, with nobody to see it.
        if (ServesAnotherModelForATurn(modelId))
        {
            return Refused(VllmActionOutcome.Busy, OtherModelBusy);
        }

        // Claimed before the admission: a second start's admission would hold the model lock the running test's start takes without
        // waiting, and that run would end not run.
        if (!_inFlight.TryAdd(modelId, value: true))
        {
            return Refused(VllmActionOutcome.Busy, AlreadyRunning);
        }

        var started = false;
        try
        {
            // The final admission: a delete that finished during the probes is a 404, one still running holds the lock, and a later
            // one leaves the detached run to end at its own lookup.
            using (var admission = await _models.AcquireModelLockOrNullAsync(modelId, TimeSpan.Zero, ct))
            {
                if (admission is null)
                {
                    return Refused(VllmActionOutcome.Busy, ModelLockBusy);
                }

                if (_models.FindEntry(modelId) is null)
                {
                    return Refused(VllmActionOutcome.NotFound, NoLongerAdded);
                }
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    _ = await RunAsync(modelId, _shutdown.Token);
                }
                catch (OperationCanceledException)
                {
                    // The host stopped; nothing is recorded for a test that did not finish.
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "The vLLM load test of {ModelId} failed unexpectedly.", modelId);
                }
                finally
                {
                    _ = _inFlight.TryRemove(modelId, out _);
                }
            }, CancellationToken.None);
            started = true;
            return new VllmActionResult
            {
                Outcome = VllmActionOutcome.Started
            };
        }
        finally
        {
            // A refused or failed admission gives the claim back; a started run gives it back when it ends.
            if (!started)
            {
                _ = _inFlight.TryRemove(modelId, out _);
            }
        }
    }

    /// <summary>Runs the load test to its end and records the outcome; the result's message is the failed step for a failure.</summary>
    internal async Task<VllmActionResult> RunAsync(string modelId, CancellationToken ct)
    {
        // Deleted after the admission: the detached run ends here, with nothing to record against.
        if (_models.FindEntry(modelId) is null)
        {
            return Refused(VllmActionOutcome.NotFound, NoLongerAdded);
        }

        VllmServerLease lease;
        try
        {
            lease = await _coordinator.AcquireForVerificationAsync(modelId, ct);
        }
        catch (ManagedModelBusyException)
        {
            // Another model took the server after the start check: the row says so, and a previous pass stays offered.
            await RecordFailureIfFreeAsync(modelId, OtherModelBusy, keepVerification: true, ct);
            return Refused(VllmActionOutcome.Busy, OtherModelBusy);
        }
        catch (VllmServerStartException exception) when (exception.Failure == VllmServerStartFailure.Busy)
        {
            // Other work held the GPU, the runtime or the model: no request ran, so a previous pass stays offered.
            var notRun = "The load test did not run: " + exception.Message;
            await RecordFailureIfFreeAsync(modelId, notRun, keepVerification: true, ct);
            return Refused(VllmActionOutcome.Busy, notRun);
        }
        catch (VllmServerStartException exception)
        {
            await RecordFailureIfFreeAsync(modelId, "Start: " + exception.Message, keepVerification: false, ct);
            return Refused(VllmActionOutcome.Failed, "Start: " + exception.Message);
        }

        await using (lease)
        {
            using var modelLock = await _models.AcquireModelLockOrNullAsync(modelId, TimeSpan.Zero, ct);
            if (modelLock is null)
            {
                return Refused(VllmActionOutcome.Busy, ModelLockBusy);
            }

            // Under the lock: the key recorded is the probed generation's own, and only while it is still the one in force, so a
            // generation started before an edit or a runtime change never earns the newer launch a pass.
            var key = lease.LaunchKey;
            if (key is null || !string.Equals(key, await _models.CurrentVerificationKeyAsync(modelId, ct), StringComparison.Ordinal)
                            || _models.FindEntry(modelId) is not { } entry)
            {
                return Refused(VllmActionOutcome.Failed, "The model or the vLLM runtime changed while the server started. Verify again.");
            }

            using var handler = new SocketsHttpHandler
            {
                ConnectCallback = (_, token) => _coordinator.ConnectAsync(lease.Generation, token),
                UseProxy = false
            };
            using var http = new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = BaseAddress,
                Timeout = RequestTimeout
            };
            var steps = new Steps(http, entry);

            string? failure;
            var budgetSupported = false;
            try
            {
                failure = await steps.RunDeclaredAsync(ct);
                if (failure is null && entry.Capabilities.HasFlag(VllmModelCapabilities.ThinkingBudgetCandidate))
                {
                    try
                    {
                        budgetSupported = await steps.BudgetIsEnforcedAsync(ct);
                    }
                    catch (Exception exception) when (IsTransportFailure(exception, ct))
                    {
                        // The budget is optional: an unanswered probe leaves it unproven, never the required checks that passed.
                        _logger.LogWarning("The vLLM thinking-budget probe of {ModelId} did not complete; the budget is not offered.", modelId);
                    }
                }
            }
            catch (Exception exception) when (IsTransportFailure(exception, ct))
            {
                // Own wording: a socket error's text can carry a path.
                failure = steps.Current + exception switch
                {
                    // The first request: a template that refuses the system role answers 400 to every real turn as well.
                    HttpRequestException { StatusCode: HttpStatusCode.BadRequest } when steps.Current == "Chat" =>
                        ": the server refused a turn with a system prompt (400). Every chat turn carries one, so the model's chat template must accept the system role.",
                    HttpRequestException { StatusCode: { } status } => $": the server answered {(int)status}.",
                    _ => ": the server did not answer."
                };
            }

            if (!string.Equals(key, await _models.CurrentVerificationKeyAsync(modelId, ct), StringComparison.Ordinal))
            {
                return Refused(VllmActionOutcome.Failed, "The model, GPU or vLLM profile changed during verification. Verify again.");
            }

            if (failure is not null)
            {
                await _models.RecordVerificationFailureAsync(modelId, failure, ct);
                _logger.LogWarning("The vLLM load test of {ModelId} failed: {Failure}", modelId, failure);
                return Refused(VllmActionOutcome.Failed, failure);
            }

            await _models.RecordVerificationAsync(modelId, key, budgetSupported, ct);
            _logger.LogInformation("The vLLM load test of {ModelId} passed (budget supported: {BudgetSupported}).", modelId, budgetSupported);
            return new VllmActionResult
            {
                Outcome = VllmActionOutcome.Completed
            };
        }
    }

    // A request the server failed or never answered; the caller's own cancellation is not one and propagates.
    private static bool IsTransportFailure(Exception exception, CancellationToken ct) =>
        exception is HttpRequestException or ExternalProviderModelUnavailableException or JsonException
        || (exception is TaskCanceledException && !ct.IsCancellationRequested);

    /// <summary>True while the server starts another model, or serves one for a lease holder: a lease for this model would fail busy.</summary>
    private bool ServesAnotherModelForATurn(string modelId) =>
        _coordinator.State is { ModelId: { } serving } state
        && !string.Equals(serving, modelId, StringComparison.Ordinal)
        && (state.Phase == VllmServerPhase.Starting || state is { Phase: VllmServerPhase.Ready, Leases: > 0 });

    private async Task RecordFailureIfFreeAsync(string modelId, string failure, bool keepVerification, CancellationToken ct)
    {
        using var modelLock = await _models.AcquireModelLockOrNullAsync(modelId, TimeSpan.Zero, ct);
        if (modelLock is not null)
        {
            try
            {
                await (keepVerification
                    ? _models.RecordVerificationNotRunAsync(modelId, failure, ct)
                    : _models.RecordVerificationFailureAsync(modelId, failure, ct));
            }
            catch (InvalidOperationException)
            {
                // Deleted meanwhile: nothing to record against.
            }
        }
    }

    /// <summary>The requests of one run; <see cref="Current" /> names the step a transport failure interrupted.</summary>
    private sealed class Steps
    {
        private const string ThinkingPrompt = "What is 37 multiplied by 43? Think it through step by step, then give the number.";

        private readonly VllmCatalogEntry _entry;
        private readonly HttpClient _http;
        private int? _controlReasoningTokens;

        public Steps(HttpClient http, VllmCatalogEntry entry)
        {
            _http = http;
            _entry = entry;
        }

        public string Current { get; private set; } = "Chat";

        /// <summary>Every declared step but the budget; the failed step's user-safe message, or <see langword="null" /> when all passed.</summary>
        public async Task<string?> RunDeclaredAsync(CancellationToken ct)
        {
            Current = "Chat";
            var chat = await SendAsync(Request("Reply with the single word: ready.", maxTokens: 32), ct);
            if (string.IsNullOrWhiteSpace(Content(chat)))
            {
                return "Chat: the model answered with no text.";
            }

            if (_entry.Capabilities.HasFlag(VllmModelCapabilities.Tools))
            {
                Current = "Tool call";
                var tool = Request("What is the weather in Paris? Use the tool.", maxTokens: 128);
                tool["tools"] = new JsonArray(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = ToolName,
                        ["description"] = "Returns the current weather for a city.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["city"] = new JsonObject
                                {
                                    ["type"] = "string"
                                }
                            },
                            ["required"] = new JsonArray("city")
                        }
                    }
                });
                tool["tool_choice"] = "required";
                if (!IsToolCall(await SendAsync(tool, ct)))
                {
                    return "Tool call: the model returned no parsed call to the offered tool.";
                }
            }

            if (_entry.Capabilities.HasFlag(VllmModelCapabilities.Vision))
            {
                Current = "Vision";
                var vision = Request(prompt: null, maxTokens: 32);
                vision["messages"] = new JsonArray(SystemMessage(), new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = "What colour is this image? Answer in one word."
                        },
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject
                            {
                                ["url"] = "data:image/png;base64," + FixturePngBase64
                            }
                        })
                });
                if (string.IsNullOrWhiteSpace(Content(await SendAsync(vision, ct))))
                {
                    return "Vision: the model answered the image with no text.";
                }
            }

            if (_entry.Capabilities.HasFlag(VllmModelCapabilities.ThinkingSwitch))
            {
                Current = "Thinking switch";
                if (!string.IsNullOrEmpty(Reasoning(await SendAsync(Request(ThinkingPrompt, maxTokens: 64), ct))))
                {
                    return "Thinking switch: the model reasoned although thinking was switched off.";
                }

                var on = await SendAsync(Request(ThinkingPrompt, maxTokens: 512, thinking: true), ct);
                if (string.IsNullOrEmpty(Reasoning(on)))
                {
                    return "Thinking switch: the model did not reason although thinking was switched on.";
                }

                _controlReasoningTokens = ReasoningTokens(on);
            }

            return null;
        }

        /// <summary>True only when a budgeted turn stays within the bound while the unbudgeted control exceeds it; any refusal is false.</summary>
        public async Task<bool> BudgetIsEnforcedAsync(CancellationToken ct)
        {
            Current = "Thinking budget";
            var control = _controlReasoningTokens;
            if (control is null)
            {
                var off = await PostAsync(Request(ThinkingPrompt, maxTokens: 512, thinking: true), ct);
                control = off.Status == HttpStatusCode.OK ? ReasoningTokens(off.Body) : null;
            }

            var budgeted = Request(ThinkingPrompt, maxTokens: 512, thinking: true);
            budgeted["thinking_token_budget"] = BudgetTokens;
            var answer = await PostAsync(budgeted, ct);
            return answer.Status == HttpStatusCode.OK
                   && control > BudgetTokens + BudgetSlackTokens
                   && ReasoningTokens(answer.Body) <= BudgetTokens + BudgetSlackTokens;
        }

        private JsonObject Request(string? prompt, int maxTokens, bool thinking = false)
        {
            var request = new JsonObject
            {
                ["model"] = _entry.Id,
                ["temperature"] = 0,
                ["max_tokens"] = maxTokens,
                ["stream"] = false
            };
            if (prompt is not null)
            {
                request["messages"] = new JsonArray(SystemMessage(), new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = prompt
                });
            }

            // Explicit either way: a thinking model would otherwise spend a short cap on reasoning and return no text.
            if (_entry.Capabilities.HasFlag(VllmModelCapabilities.ThinkingSwitch))
            {
                request["chat_template_kwargs"] = new JsonObject
                {
                    ["enable_thinking"] = thinking
                };
            }

            return request;
        }

        // Every real turn carries the engine's system prompt; a template that refuses the system role must fail here, not in a turn.
        private static JsonObject SystemMessage() =>
            new()
            {
                ["role"] = "system",
                ["content"] = "You are a helpful assistant."
            };

        private async Task<JsonNode?> SendAsync(JsonObject request, CancellationToken ct)
        {
            var answer = await PostAsync(request, ct);
            return answer.Status == HttpStatusCode.OK
                ? answer.Body
                : throw new HttpRequestException($"The server answered {(int)answer.Status}.", inner: null, answer.Status);
        }

        private async Task<Answer> PostAsync(JsonObject request, CancellationToken ct)
        {
            using var response = await _http.PostAsJsonAsync("chat/completions", request, ct);
            var body = response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) : null;
            return new Answer(response.StatusCode, body);
        }

        private static JsonNode? Message(JsonNode? body) =>
            body?["choices"]?[0]?["message"];

        private static string? Content(JsonNode? body) =>
            Message(body)?["content"]?.GetValueKind() == JsonValueKind.String ? Message(body)!["content"]!.GetValue<string>() : null;

        // vLLM 0.34 names the field "reasoning"; earlier builds used "reasoning_content".
        private static string? Reasoning(JsonNode? body) =>
            new[]
                {
                    "reasoning",
                    "reasoning_content"
                }
                .Select(name => Message(body)?[name])
                .FirstOrDefault(static node => node?.GetValueKind() == JsonValueKind.String)
                ?.GetValue<string>();

        /// <summary>
        ///     The server's reasoning-token count, or <see langword="null" /> when it reports none: an unreported count proves no bound.
        ///     Any other shape (a parent that is not an object, a fraction, a negative or a string) is unreported, never a throw.
        /// </summary>
        private static int? ReasoningTokens(JsonNode? body) =>
            body is JsonObject root
            && root["usage"] is JsonObject usage
            && usage["completion_tokens_details"] is JsonObject details
            && details["reasoning_tokens"] is JsonValue value
            && value.GetValueKind() == JsonValueKind.Number
            && value.TryGetValue<int>(out var tokens)
            && tokens >= 0
                ? tokens
                : null;

        private static bool IsToolCall(JsonNode? body)
        {
            var function = Message(body)?["tool_calls"]?[0]?["function"];
            if (function?["name"]?.GetValueKind() != JsonValueKind.String
                || !string.Equals(function["name"]!.GetValue<string>(), ToolName, StringComparison.Ordinal)
                || function["arguments"]?.GetValueKind() != JsonValueKind.String)
            {
                return false;
            }

            try
            {
                return JsonNode.Parse(function["arguments"]!.GetValue<string>()) is JsonObject;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    private sealed class Answer
    {
        public Answer(HttpStatusCode status, JsonNode? body)
        {
            Status = status;
            Body = body;
        }

        public HttpStatusCode Status { get; }

        public JsonNode? Body { get; }
    }
}
