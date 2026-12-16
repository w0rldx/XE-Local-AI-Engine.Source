namespace XE_Local_AI_Engine.Tests.Telemetry;

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Common.Telemetry;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Events.Implementation;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

// Asserts the instruments publish on the shared "XE.Node" meter with their documented, bounded tags, captured through
// a real MeterListener (OpenTelemetry's own surface): a wrong meter name or dropped tag silently loses the signal.
[NotInParallel] // Serial so a sibling test's node-meter emission cannot bleed into a capture window.
[Category(TestCategories.Unit)]
public sealed class NodeMetricsInstrumentPublicationTests
{
    [Test]
    public void SwarmElapsed_ReportsPhaseAndSharingWithoutWorkspaceOrModelIdentifiers()
    {
        using var capture = new NodeMeterCapture();
        InvocationEfficiencyTelemetry.SwarmPhase("permit", true, 12.5);
        var reading = capture.Doubles("swarm_elapsed_ms").Single();
        AssertEx.Equal(12.5, reading.Value);
        AssertEx.Equal("permit", (string?)reading.Tag("phase"));
        AssertEx.True(reading.Tag("shared") is true);
        AssertEx.Null(reading.Tag("workspace"));
        AssertEx.Null(reading.Tag("model"));
    }

    [Test]
    public void TurnToModelLoadStartMs_RecordsOnNodeMeter_WithProviderTag()
    {
        using var capture = new NodeMeterCapture();

        NodeMetrics.TurnToModelLoadStartMs.Record(1234.5, new KeyValuePair<string, object?>("provider", "local"));

        var measurements = capture.Doubles("turn_to_model_load_start_ms");
        AssertEx.Equal(expected: 1, measurements.Count);
        AssertEx.Equal(expected: 1234.5, measurements[0].Value);
        AssertEx.Equal("local", (string?)measurements[0].Tag("provider"));
    }

    [Test]
    public void ModelReadyToFirstOutputMs_RecordsOnNodeMeter_WithProviderTag()
    {
        using var capture = new NodeMeterCapture();

        NodeMetrics.ModelReadyToFirstOutputMs.Record(42.0, new KeyValuePair<string, object?>("provider", "remote"));

        var measurements = capture.Doubles("model_ready_to_first_output_ms");
        AssertEx.Equal(expected: 1, measurements.Count);
        AssertEx.Equal(expected: 42.0, measurements[0].Value);
        AssertEx.Equal("remote", (string?)measurements[0].Tag("provider"));
    }

    [Test]
    public void ConversationSearchIndex_ReportsItsConversationsAndCharacters_AsTheyAreStoredReplacedAndDropped()
    {
        using var capture = new NodeMeterCapture();
        var index = new ConversationSearchIndex();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        index.Store(first, SearchDocument("abc", "0123456789"));
        index.Store(second, SearchDocument(title: null, "12345"));
        index.Store(first, SearchDocument("abc", "01234"));
        AssertEx.Equal(expected: 2L, capture.CountLong("chat_search_indexed_conversations"));
        AssertEx.Equal(expected: 13L, capture.CountLong("chat_search_indexed_chars"), "Title and content of every held conversation; a replacement counts only its own size.");

        index.Store(first, document: null);
        index.Store(first, document: null);
        AssertEx.Equal(expected: 1L, capture.CountLong("chat_search_indexed_conversations"), "A drop of an absent conversation changes nothing.");
        AssertEx.Equal(expected: 5L, capture.CountLong("chat_search_indexed_chars"));
    }

    [Test]
    public void ConversationSearchIndex_PastItsThreshold_WarnsOncePerCrossing_AndReportsTheState()
    {
        using var capture = new NodeMeterCapture();
        var logger = new RecordingLogger<ConversationSearchIndex>();
        var index = new ConversationSearchIndex(logger, warningThresholdChars: 10);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        index.Store(first, SearchDocument(title: null, "123456"));
        AssertEx.Equal(expected: 0L, capture.CountLong("chat_search_indexed_chars_over_threshold"));
        AssertEx.Empty(logger.Entries, "Below the threshold nothing is logged.");

        index.Store(second, SearchDocument(title: null, "12345"));
        index.Store(second, SearchDocument(title: null, "1234567"));
        AssertEx.Equal(expected: 1L, capture.CountLong("chat_search_indexed_chars_over_threshold"));
        AssertEx.Equal(expected: 1, logger.Entries.Count, "Staying past the threshold does not warn again.");
        AssertEx.Equal(LogLevel.Warning, logger.Entries[0].Level);
        AssertEx.Contains(logger.Entries[0].Message, "11 chars", message: "The warning names what the index held when it crossed.");

        index.Store(second, document: null);
        index.Store(second, SearchDocument(title: null, "1234"));
        AssertEx.Equal(expected: 1L, capture.CountLong("chat_search_indexed_chars_over_threshold"), "Down to 0 when it dropped below, back to 1 on the second crossing.");
        AssertEx.Equal(expected: 2, logger.Entries.Count, "Dropping below re-arms the warning.");
    }

    [Test]
    public void InvocationCancelledTotal_RecordsOnNodeMeter_WithCategoryTag()
    {
        using var capture = new NodeMeterCapture();

        NodeMetrics.InvocationCancelledTotal.Add(1, new KeyValuePair<string, object?>("category", "user"));
        NodeMetrics.InvocationCancelledTotal.Add(1, new KeyValuePair<string, object?>("category", "operator_eject"));

        AssertEx.Equal(expected: 2L, capture.CountLong("invocation_cancelled_total"));
        AssertEx.Contains(capture.LongTagValues("invocation_cancelled_total", "category"), (object?)"user");
        AssertEx.Contains(capture.LongTagValues("invocation_cancelled_total", "category"), (object?)"operator_eject");
    }

    // An unloaded model is an outcome like a cancel: the dispatcher ends it Cancelled with its own category and counts no failure,
    // while a real failure reported the same way still counts.
    [Test]
    public async Task ReportInvocationFailed_ModelEjected_EndsCancelled_AndCountsNoFailure()
    {
        using var capture = new NodeMeterCapture();
        var dispatcher = new WorkerEventDispatcher(Substitute.For<IInvocationRunner>(),
            Substitute.For<IInvocationHistory>(),
            NullLogger<WorkerEventDispatcher>.Instance,
            TimeProvider.System);
        var ejected = RuntimePackageBuilder.Valid().WithInvocationId(Guid.NewGuid()).Build();

        await using (await dispatcher.ReportInvocationAssignedAsync(ejected))
        {
            await dispatcher.ReportInvocationFailedAsync(ejected.InvocationId, "The model was unloaded while this request was running.", FailureCategory.ModelEjected,
                showCancelReason: true);
        }

        var state = AssertEx.NotNull(dispatcher.CurrentInvocation);
        AssertEx.Equal(InvocationStatus.Cancelled, state.Status);
        AssertEx.Equal(FailureCategory.ModelEjected, state.FailureCategory);
        AssertEx.Equal("The model was unloaded while this request was running.", state.ChatError, "an eject's reason is shown, unlike a plain Stop's.");
        AssertEx.False(capture.LongTagValues("invocation_failed_total", "source").Contains(nameof(FailureCategory.ModelEjected)), "an eject is not a failure.");

        var failed = RuntimePackageBuilder.Valid().WithInvocationId(Guid.NewGuid()).Build();
        await using (await dispatcher.ReportInvocationAssignedAsync(failed))
        {
            await dispatcher.ReportInvocationFailedAsync(failed.InvocationId, "Provider unreachable.", FailureCategory.ModelLoadFailed);
        }

        AssertEx.Equal(InvocationStatus.Failed, AssertEx.NotNull(dispatcher.CurrentInvocation).Status);
        AssertEx.Contains(capture.LongTagValues("invocation_failed_total", "source"), (object?)nameof(FailureCategory.ModelLoadFailed));
    }

    [Test]
    public void LlamaServerLoadTelemetry_RecordsBoundedPhaseAndPlacementDimensions()
    {
        using var capture = new NodeMeterCapture();
        var telemetry = new NodeMetricsLlamaServerLoadTelemetry();

        telemetry.RecordLoad(new LlamaServerLoadObservation
        {
            Role = ModelRole.Chat,
            Variant = GpuVariant.Cuda,
            RuntimeVersion = "b10375",
            RuntimeSha256 = new string('A', 64),
            ReadinessDurationMs = 1250.5,
            Outcome = LlamaServerReadinessOutcome.Ready,
            Placement = LlamaServerPlacementOutcome.Partial,
            AttemptKind = LlamaServerLoadAttemptKind.SafeRetry,
            SpeculativeModeClass = SpeculativeModeClass.MainModelHeads,
            ModelName = "llama3"
        });

        var durations = capture.Doubles("llama_server_load_readiness_duration_ms");
        AssertEx.Equal(expected: 1, durations.Count);
        var duration = durations[0];
        AssertEx.Equal(expected: 1250.5, duration.Value);
        AssertEx.Equal("chat", (string?)duration.Tag("role"));
        AssertEx.Equal("cuda", (string?)duration.Tag("variant"));
        AssertEx.Equal("ready", (string?)duration.Tag("outcome"));

        AssertEx.Equal(expected: 1L, capture.CountLong("llama_server_load_total"));
        AssertEx.Contains(capture.LongTagValues("llama_server_load_total", "placement"), (object?)"partial");
        AssertEx.Contains(capture.LongTagValues("llama_server_load_total", "attempt"), (object?)"safe_retry");
        AssertEx.Contains(capture.LongTagValues("llama_server_load_total", "speculation"), (object?)"main_model_heads");
    }

    // A single captured measurement plus a helper to read one of its tag values by key.
    private readonly record struct CapturedMeasurement(double Value, IReadOnlyDictionary<string, object?> Tags)
    {
        public object? Tag(string key)
        {
            return Tags.TryGetValue(key, out var value) ? value : null;
        }
    }

    // Captures increments/records of the node meter's instruments for the duration of a test, retaining the tag set of
    // each measurement so both value and dimension can be asserted. Filters to "XE.Node" so unrelated meters are ignored.
    private static ConversationSearchDocument SearchDocument(string? title, string content) =>
        new()
        {
            Title = title,
            Content = content,
            CreatedAtUtc = 0,
            LastSeenUtc = 0,
            Origin = NodeChatOriginValues.Local,
            IsPinned = false,
            Archived = false
        };

    private sealed class NodeMeterCapture : IDisposable
    {
        private readonly ConcurrentBag<(string Name, CapturedMeasurement Measurement)> _doubles = [];
        private readonly ConcurrentBag<(string Name, long Value, IReadOnlyDictionary<string, object?> Tags)> _longs = [];
        private readonly MeterListener _listener = new();

        public NodeMeterCapture()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Meter.Name, NodeMetrics.MeterName, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
                _doubles.Add((instrument.Name, new CapturedMeasurement(measurement, ToDictionary(tags)))));
            _listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
                _longs.Add((instrument.Name, measurement, ToDictionary(tags))));
            _listener.Start();
        }

        public IReadOnlyList<CapturedMeasurement> Doubles(string instrumentName)
        {
            return _doubles
                   .Where(entry => string.Equals(entry.Name, instrumentName, StringComparison.Ordinal))
                   .Select(entry => entry.Measurement)
                   .ToArray();
        }

        public long CountLong(string instrumentName)
        {
            return _longs.Where(entry => string.Equals(entry.Name, instrumentName, StringComparison.Ordinal)).Sum(entry => entry.Value);
        }

        public IReadOnlyList<object?> LongTagValues(string instrumentName, string tagKey)
        {
            return _longs
                   .Where(entry => string.Equals(entry.Name, instrumentName, StringComparison.Ordinal))
                   .Select(entry => entry.Tags.TryGetValue(tagKey, out var value) ? value : null)
                   .ToArray();
        }

        public void Dispose()
        {
            _listener.Dispose();
        }

        private static IReadOnlyDictionary<string, object?> ToDictionary(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags)
            {
                dictionary[tag.Key] = tag.Value;
            }

            return dictionary;
        }
    }
}
