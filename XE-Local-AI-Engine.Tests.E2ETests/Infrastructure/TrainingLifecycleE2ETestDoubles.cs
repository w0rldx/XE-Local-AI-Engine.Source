namespace XE_Local_AI_Engine.Tests.E2ETests.Infrastructure;

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Training.Evaluation;
using XE_Local_AI_Engine.Client.Services.Training.Runs;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.Training.Contracts;

/// <summary>Only the external processes, transient runtime and final registry I/O are scripted.</summary>
public static class TrainingLifecycleE2ETestDoubles
{
    public const string InstalledBaseModel = "e2e-base:Q4_K_M";
    public const string InstalledBaseFingerprint = "e2e-base-fingerprint";

    public enum Stage
    {
        RunFrozen,
        TrainingSucceeded,
        ExportStaged,
        SmokePassed,
        BaseEvaluationSucceeded,
        TunedEvaluationSucceeded,
        ComparisonCreated,
        QualityPassed,
        Promoted
    }

    public sealed class Verdicts
    {
        private readonly object _gate = new();
        private readonly HashSet<Stage> _stages = [];

        public void Reset()
        {
            lock (_gate) { _stages.Clear(); }
        }

        public void Record(Stage stage)
        {
            lock (_gate) { _ = _stages.Add(stage); }
        }

        public IReadOnlyList<Stage> Snapshot()
        {
            lock (_gate) { return _stages.OrderBy(static x => x).ToArray(); }
        }

        public void AssertComplete()
        {
            var missing = Enum.GetValues<Stage>().Except(Snapshot()).ToArray();
            if (missing.Length != 0)
            {
                throw new InvalidOperationException("Training lifecycle E2E skipped required verdicts: " + string.Join(", ", missing));
            }
        }
    }

    public sealed class Defaults : ITrainingOptionDefaultsCalculator
    {
        private static readonly TrainingRunDefaults Value = new()
        {
            Options = new TrainingRunOptionsV1(),
            Estimate = new TrainingFootprintEstimate
            {
                GpuBytes = 1,
                RamBytes = 1,
                ParameterCount = 1,
                TrainableParameterCount = 1,
                Experimental = false
            },
            AvailableVramBytes = 1,
            VramKnown = true,
            Fits = true,
            RejectionReason = null
        };

        public Task<TrainingRunDefaults> ComputeAsync(Guid baseArtifactId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Value);

        public Task<TrainingRunDefaults> ResolveAsync(Guid baseArtifactId, TrainingRunOptionsV1? requested, CancellationToken cancellationToken = default) =>
            Task.FromResult(requested is null
                ? Value
                : Value with
                {
                    Options = requested
                });

        public Task<TrainingFootprintEstimate> EstimateAsync(Guid baseArtifactId, TrainingRunOptionsV1 options, CancellationToken cancellationToken = default) =>
            Task.FromResult(Value.Estimate);
    }

    public sealed class Linker : IInstalledBaseModelLinker
    {
        private static readonly InstalledBaseModelLink Link = new()
        {
            ModelName = InstalledBaseModel,
            RepoId = "e2e/base",
            ContentFingerprint = InstalledBaseFingerprint
        };

        public Task<IReadOnlyList<InstalledBaseModelLink>> SuggestAsync(string baseRepoId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstalledBaseModelLink>>([Link]);

        public Task<InstalledBaseModelLink?> ResolveAsync(string baseRepoId, string? explicitModelName, CancellationToken cancellationToken = default) =>
            string.IsNullOrWhiteSpace(explicitModelName) || string.Equals(explicitModelName, InstalledBaseModel, StringComparison.Ordinal)
                ? Task.FromResult<InstalledBaseModelLink?>(Link)
                : throw new TrainingRunRejectedException($"'{explicitModelName}' is not the deterministic E2E base model.");
    }

    public sealed class Runtime : ITrainingRuntimeService
    {
        public Task<TrainingRuntimeInstallResult> InstallAsync(Func<CancellationToken, Task<bool>>? admitAsync, CancellationToken ct) =>
            Task.FromResult(new TrainingRuntimeInstallResult
            {
                Outcome = TrainingRuntimeInstallOutcome.AlreadyRunning
            });

        public TrainingRuntimeStatus GetStatus() =>
            new()
            {
                Phase = TrainingRuntimePhase.Ready,
                IsRunning = false,
                Terminal = true,
                LogLines = [],
                LogStartSequence = 0,
                SanitizedError = null,
                Installed = null,
                StartedAtUtc = null,
                CompletedAtUtc = null
            };

        public Task<TrainingRuntimeRemoveOutcome> RemoveAsync(Func<CancellationToken, Task<bool>>? admitAsync, CancellationToken ct) =>
            Task.FromResult(TrainingRuntimeRemoveOutcome.AlreadyRunning);

        public bool Cancel() =>
            false;

        public string ResolveInterpreterPath() =>
            "/e2e/python";
    }

    public sealed class Capacity : ITrainingCapacityGate
    {
        public Task<TrainingCapacityReservation> ReserveAsync(TrainingFootprintEstimate estimate, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TrainingCapacityReservation
            {
                Granted = true,
                Reason = null,
                Handle = null
            });
    }

    public sealed class ProcessSpawner : ITrainingProcessSpawner
    {
        /// <summary>The Python scripts' own constants, written out: the double stands in for them, not for the host.</summary>
        private const int TrainJobContractVersion = 2;

        private const int ExportJobContractVersion = 1;

        public ITrainingProcessHandle Spawn(TrainingSpawnRequest request)
        {
            IReadOnlyList<string> lines = [];
            if (request.Arguments[0].EndsWith("train.py", StringComparison.Ordinal))
            {
                using var job = JsonDocument.Parse(File.ReadAllBytes(request.Arguments[2]));
                // Plays train.py's side of the contract (trainlib.CONTRACT_VERSION = 2): a job it would refuse fails here too.
                RequireContract(job, TrainJobContractVersion, "train.py");
                if (job.RootElement.GetProperty("tools").ValueKind != JsonValueKind.Array)
                {
                    throw new InvalidOperationException("train.py job carries no tools array.");
                }

                var output = job.RootElement.GetProperty("outputDir").GetString()!;
                var adapter = Path.Combine(output, "adapter");
                Directory.CreateDirectory(adapter);
                File.WriteAllText(Path.Combine(adapter, "adapter_config.json"), "{}");
                File.WriteAllBytes(Path.Combine(adapter, "adapter_model.safetensors"), [1, 2, 3]);
                lines =
                [
                    $"{{\"event\":\"handshake\",\"contractVersion\":{TrainJobContractVersion}}}",
                    "{\"event\":\"phase\",\"phase\":\"training\"}",
                    JsonSerializer.Serialize(new
                    {
                        @event = "artifact",
                        kind = "HfAdapterDir",
                        path = adapter
                    }),
                    "{\"event\":\"done\",\"cancelled\":false}"
                ];
            }
            else if (request.Arguments[0].EndsWith("export.py", StringComparison.Ordinal))
            {
                using var job = JsonDocument.Parse(File.ReadAllBytes(request.Arguments[2]));
                RequireContract(job, ExportJobContractVersion, "export.py");
                Directory.CreateDirectory(Path.Combine(job.RootElement.GetProperty("outputDir").GetString()!, "merged-hf"));
            }
            else if (request.Arguments[0].Contains("convert_hf_to_gguf", StringComparison.Ordinal))
            {
                File.WriteAllText(request.Arguments[4], "e2e-f16");
            }
            else if (request.ExecutablePath.EndsWith(LlamaCppToolBinaries.QuantizerFileName, StringComparison.Ordinal))
            {
                File.WriteAllText(request.Arguments[1], "e2e-quantized");
            }
            else
            {
                throw new InvalidOperationException($"Unscripted training lifecycle spawn: {request.ExecutablePath} {string.Join(' ', request.Arguments)}");
            }

            return new Handle(lines);
        }

        private static void RequireContract(JsonDocument job, int expected, string script)
        {
            var actual = job.RootElement.GetProperty("contractVersion").GetInt32();
            if (actual != expected)
            {
                throw new InvalidOperationException($"{script} speaks job contract {expected}, the host wrote {actual}.");
            }
        }

        private sealed class Handle : ITrainingProcessHandle
        {
            private readonly IReadOnlyList<string> _lines;

            public Handle(IReadOnlyList<string> lines)
            {
                _lines = lines;
            }

            public TrainingLaunchReceipt Receipt { get; } = new()
            {
                Pid = 4242,
                Pgid = 4242,
                ExecutablePath = "/e2e/python",
                StartTicks = 1,
                RunToken = "e2e-token"
            };

            public async IAsyncEnumerable<string> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                foreach (var line in _lines)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return line;
                }

                await Task.CompletedTask;
            }

            public Task<int> WaitForExitAsync(CancellationToken cancellationToken) =>
                Task.FromResult(0);

            public void RequestStop() { }
            public void KillGroup() { }
            public void Dispose() { }

            public ConcurrentQueue<string> WrittenLines { get; } = new();

            public Task WriteLineAsync(string line, CancellationToken cancellationToken)
            {
                WrittenLines.Enqueue(line);
                return Task.CompletedTask;
            }
        }
    }

    public sealed class ConvertScripts : IConvertScriptProvisioner
    {
        private static readonly ConvertScriptPaths Paths = new()
        {
            HfToGgufScriptPath = "/e2e/convert_hf_to_gguf.py",
            LoraToGgufScriptPath = "/e2e/convert_lora_to_gguf.py",
            GgufPyDirectory = "/e2e/gguf-py",
            SourceCommit = "e2e"
        };

        public bool TryResolve([NotNullWhen(true)] out ConvertScriptPaths? paths)
        {
            paths = Paths;
            return true;
        }

        public Task<ConvertScriptPaths> EnsureAsync(CancellationToken ct) =>
            Task.FromResult(Paths);
    }

    public sealed class BinaryManager : ILlamaCppBinaryManager
    {
        private readonly string _server;

        public BinaryManager(string root)
        {
            var bin = Path.Combine(root, "training-lifecycle-runtime");
            Directory.CreateDirectory(bin);
            _server = Path.Combine(bin, "llama-server");
            File.WriteAllText(_server, "server");
            File.WriteAllText(Path.Combine(bin, LlamaCppToolBinaries.QuantizerFileName), "quantizer");
        }

        public Task<LlamaBinary> EnsureBinaryAsync(GpuVariant variant, CancellationToken ct) =>
            Task.FromResult(new LlamaBinary
            {
                ServerExecutablePath = _server,
                Version = "e2e",
                Variant = GpuVariant.Cpu,
                IsPinnedFallback = true
            });

        public Task<LlamaBinary> EnsureBinaryAsync(GpuVariant variant, ILlamaServerRuntimeMutationLease mutationLease, CancellationToken ct) =>
            EnsureBinaryAsync(variant, ct);

        // The fixture writes the server file in its constructor, so it is genuinely already installed.
        public Task<LlamaBinary?> FindInstalledBinaryAsync(GpuVariant variant, CancellationToken ct) =>
            Task.FromResult<LlamaBinary?>(new LlamaBinary
            {
                ServerExecutablePath = _server,
                Version = "e2e",
                Variant = GpuVariant.Cpu,
                IsPinnedFallback = true
            });

        public Task<LlamaBinary> InstallTagAsync(string tag, string assetName, string digestSha256, long expectedSize, GpuVariant variant, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<InstalledRuntimeState> AdoptCudaSourceBuildAsync(string buildBinDir, string tag, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task RemoveSourceBuildAsync(CancellationToken ct) =>
            Task.CompletedTask;
    }

    public sealed class VariantSelector : IGpuVariantSelector
    {
        public Task<GpuVariant> SelectVariantAsync(CancellationToken ct) =>
            Task.FromResult(GpuVariant.Cpu);
    }

    public sealed class Inspector : IGgufImportInspector
    {
        public Task<GgufImportInspection> InspectAsync(GgufImportSource source, GgufImportInspectionMode mode, CancellationToken cancellationToken) =>
            Task.FromResult(new GgufImportInspection
            {
                SizeBytes = new FileInfo(source.AbsolutePath).Length,
                GgufVersion = 3,
                Architecture = "llama",
                Workload = GgufImportWorkload.CausalChat,
                DetectedQuantization = "Q4_K_M",
                SourceDisplayName = Path.GetFileName(source.AbsolutePath),
                Rejections = [],
                Warnings = []
            });
    }

    public sealed class TransientLauncher : ITransientLlamaServerLauncher
    {
        public Task<T> RunAsync<T>(TransientLlamaServerRequest request,
            Func<TransientLlamaServerSession, CancellationToken, Task<T>> body,
            CancellationToken ct)
        {
            if (!File.Exists(request.ModelFilePath))
            {
                throw new InvalidOperationException("Smoke was invoked without staged bytes.");
            }

            return body(new TransientLlamaServerSession
            {
                BaseAddress = new Uri("http://127.0.0.1:1/v1"),
                ModelId = Path.GetFileName(request.ModelFilePath)
            }, ct);
        }
    }

    /// <summary>Reports a resolved chat template from <c>/props</c>; the smoke gate reads nothing else natively.</summary>
    public sealed class PropsNativeClient : ILlamaServerNativeClient
    {
        public Task<LlamaServerProps?> GetPropsAsync(Uri baseAddress, CancellationToken ct) =>
            Task.FromResult<LlamaServerProps?>(new LlamaServerProps
            {
                EffectiveContextTokens = null,
                HasChatTemplate = true
            });

        public Task<string> GetMetricsTextAsync(Uri baseAddress, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LlamaServerTokenizeResponse> TokenizeAsync(Uri baseAddress, string content, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> ApplyTemplateAsync(Uri baseAddress, string? systemPrompt, string userMessage, bool disableThinking, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<LlamaServerTokenPiece>> TokenizeWithPiecesAsync(Uri baseAddress,
            string content,
            bool addSpecial,
            bool parseSpecial,
            CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LlamaServerTokenizeResponse> CountPromptTokensAsync(Uri baseAddress,
            string systemPrompt,
            string userMessage,
            IReadOnlyList<AIFunctionDeclaration> tools,
            CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<IReadOnlyList<double>>> PostEmbeddingsAsync(Uri baseAddress,
            string modelName,
            IReadOnlyList<string> inputs,
            CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LlamaServerReasoningControlResult> EndReasoningAsync(Uri baseAddress, string completionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<double>> PostRerankAsync(Uri baseAddress,
            string query,
            IReadOnlyList<string> documents,
            CancellationToken ct) =>
            throw new NotSupportedException();
    }

    public sealed class InstalledModels : IGgufModelStore, ITrainingEvaluationInstalledModelLeaseProvider
    {
        private readonly string _path;

        public InstalledModels(string root)
        {
            _path = CreateBase(root);
        }

        private static string CreateBase(string root)
        {
            var path = Path.Combine(root, "training-lifecycle-base.gguf");
            File.WriteAllText(path, "e2e-base-bytes");
            return path;
        }

        public async Task<ITrainingEvaluationInstalledModelLease> AcquireAsync(string modelName, CancellationToken cancellationToken) =>
            new Lease(_path, await ShaAsync(_path, cancellationToken));

        public Task<string?> ResolveModelFilePathAsync(string modelName, CancellationToken ct) =>
            Task.FromResult<string?>(_path);

        public Task<GgufAdapterLaunch?> ResolveAdapterLaunchAsync(string modelName, CancellationToken ct) =>
            Task.FromResult<GgufAdapterLaunch?>(null);

        public Task<string?> ResolveProjectorFilePathAsync(string modelName, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        public Task<IReadOnlyList<LocalModelDescriptor>> ListInstalledModelsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([
                new LocalModelDescriptor
                {
                    ModelName = InstalledBaseModel,
                    ProviderName = "llamacpp",
                    IsAvailable = true,
                    SizeBytes = new FileInfo(_path).Length,
                    ModifiedAt = null,
                    MaxContextTokens = 4096,
                    ModelContentFingerprint = InstalledBaseFingerprint
                }
            ]);

        public Task<string> ResolveModelNameAsync(GgufModelRequest request, CancellationToken ct) =>
            Task.FromResult(InstalledBaseModel);

        public Task<GgufModelHandle> EnsureModelAsync(GgufModelRequest request, IProgress<PullProgress>? progress, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task DeleteModelAsync(string modelName, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<bool> ExistsAsync(string modelName, CancellationToken ct) =>
            Task.FromResult(true);

        public Task<GgufModelFootprintFacts?> ResolveModelFootprintFactsAsync(string modelName, CancellationToken ct) =>
            Task.FromResult<GgufModelFootprintFacts?>(null);

        private static async Task<string> ShaAsync(string path, CancellationToken ct)
        {
            await using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        }

        private sealed class Lease : ITrainingEvaluationInstalledModelLease
        {
            private readonly string _path;
            private readonly string _sha;

            public Lease(string path, string sha)
            {
                _path = path;
                _sha = sha;
            }

            public string ModelFilePath => _path;
            public string ModelContentFingerprint => InstalledBaseFingerprint;
            public string ModelSha256 => _sha;
            public long ModelSizeBytes => new FileInfo(_path).Length;

            public ValueTask DisposeAsync() =>
                ValueTask.CompletedTask;
        }
    }

    public sealed class EvaluationHarness : ITransientLlamaServerEvaluationHarness
    {
        public Task<IReadOnlyList<TransientLlamaServerEvaluationResult<T>>> RunArmsAsync<T>(IReadOnlyList<TransientLlamaServerEvaluationRequest> requests,
            Func<int, TransientLlamaServerEvaluationSession, CancellationToken, Task<T>> body,
            CancellationToken ct) =>
            throw new NotSupportedException("The training lifecycle runs no arms.");

        public Task<IReadOnlyList<TransientLlamaServerEvaluationResult<T>>> RunArmsAsync<T>(ILlamaServerRuntimeMutationLease heldLease,
            IReadOnlyList<TransientLlamaServerEvaluationRequest> requests,
            Func<int, TransientLlamaServerEvaluationSession, CancellationToken, Task<T>> body,
            CancellationToken ct) =>
            throw new NotSupportedException("The training lifecycle runs no arms.");

        public async Task<TransientLlamaServerEvaluationResult<T>> RunAsync<T>(TransientLlamaServerEvaluationRequest request,
            Func<TransientLlamaServerEvaluationProvenance, CancellationToken, Task> bindProvenance,
            Func<TransientLlamaServerEvaluationSession, CancellationToken, Task<T>> body, CancellationToken ct)
        {
            var model = await IdentityAsync(request.ModelFilePath, request.AdapterFilePath, ct);
            var launch = LaunchReceipt();
            await bindProvenance(new TransientLlamaServerEvaluationProvenance
            {
                Model = model,
                Launch = launch
            }, ct);
            var session = new TransientLlamaServerEvaluationSession
            {
                BaseAddress = new Uri("http://127.0.0.1:1/v1"),
                ModelId = model.ModelId,
                Model = model,
                Launch = launch
            };
            var value = await body(session, ct);
            return new TransientLlamaServerEvaluationResult<T>
            {
                Value = value,
                Model = model,
                Launch = launch,
                Teardown = new TransientLlamaServerTeardownEvidence
                {
                    ProcessId = 4242,
                    TreeKillRequested = true,
                    ProcessExitObserved = true,
                    ExitObservationTimedOut = false,
                    HandleDisposed = true
                }
            };
        }

        private static async Task<TransientLlamaServerModelProvenance> IdentityAsync(string modelPath, string? adapterPath, CancellationToken ct)
        {
            var model = await File.ReadAllBytesAsync(modelPath, ct);
            var adapter = adapterPath is null ? null : await File.ReadAllBytesAsync(adapterPath, ct);
            return new()
            {
                ModelId = Path.GetFileName(modelPath),
                ModelSizeBytes = model.LongLength,
                ModelSha256 = Convert.ToHexStringLower(SHA256.HashData(model)),
                AdapterId = adapterPath is null ? null : Path.GetFileName(adapterPath),
                AdapterSizeBytes = adapter?.LongLength,
                AdapterSha256 = adapter is null ? null : Convert.ToHexStringLower(SHA256.HashData(adapter))
            };
        }

        private static LlamaServerLaunchReceipt LaunchReceipt()
        {
            var projection = new LlamaServerLaunchProjection
            {
                AutoFit = false,
                Metrics = true,
                ContextTokens = 4096,
                GpuLayers = null,
                TensorSplit = null,
                OverrideTensor = null,
                CpuMoe = false,
                KvCacheTypeK = null,
                KvCacheTypeV = null,
                FlashAttentionMode = LlamaServerLaunchProjection.FlashAttentionAuto,
                Threads = 4,
                ThreadsBatch = 4,
                BatchSize = 512,
                UbatchSize = 512,
                Parallel = 1,
                SlotContextTokens = null,
                CacheReuse = null,
                CacheRamMiB = 0,
                Jinja = true,
                Pooling = null
            };
            var exactBinaryIdentity = new string('e', 64);
            return new LlamaServerLaunchReceipt
            {
                ReceiptVersion = LlamaServerLaunchReceipt.CurrentVersion,
                Variant = GpuVariant.Cpu,
                Os = "linux",
                ExecutableVersion = "e2e",
                ExecutableSha256 = exactBinaryIdentity,
                ManifestSha256 = exactBinaryIdentity,
                LaunchProjection = projection,
                AuxAssets = new LlamaServerLaunchAuxAssets(false, false, false),
                Placement = new LlamaServerLaunchPlacement(LlamaServerPlacementOutcome.Unknown, null, null),
                EffectiveContextTokens = 4096,
                BenchmarkLaunchPolicy = LlamaServerBenchmarkLaunchPolicy.DeterministicV1
            };
        }
    }

    public sealed class ChatFactory : IInferenceChatClientFactory
    {
        public IChatClient CreateChatClient(Uri baseAddress, string modelId) =>
            new ScriptedChatClient();

        private sealed class ScriptedChatClient : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                Task.FromResult(options?.ToolMode == ChatToolMode.RequireAny
                    ? new ChatResponse(new ChatMessage(ChatRole.Assistant, new List<AIContent>
                    {
                        new FunctionCallContent("call-1", "get_weather", new Dictionary<string, object?>
                        {
                            ["location"] = "Paris, France"
                        })
                    }))
                    : new ChatResponse(new ChatMessage(ChatRole.Assistant, "no tool call")));

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
                ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask;
                yield break;
            }

            public object? GetService(Type serviceType, object? serviceKey = null) =>
                serviceType.IsInstanceOfType(this) && serviceKey is null ? this : null;

            public void Dispose() { }
        }
    }

    public sealed class Importer : IGgufModelImporter
    {
        private readonly Verdicts _verdicts;

        public Importer(Verdicts verdicts)
        {
            _verdicts = verdicts;
        }

        public async Task<PreparedGgufImport> PrepareAsync(GgufImportSource source, GgufImportDestination destination,
            IProgress<GgufImportProgress>? progress, CancellationToken cancellationToken)
        {
            var bytes = await File.ReadAllBytesAsync(source.AbsolutePath, cancellationToken);
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var entry = new GgufModelRegistryEntry
            {
                ModelName = destination.CanonicalModelName,
                RepoId = destination.CanonicalModelName,
                FileName = destination.RelativeGgufPath,
                Quant = destination.CanonicalQuant,
                LocalPath = source.AbsolutePath,
                SizeBytes = bytes.LongLength,
                Sha256 = sha,
                SourceRevision = "sha256:" + sha,
                DownloadedAtUtc = DateTimeOffset.UnixEpoch,
                Origin = destination.Origin
            };
            var sidecar = new GgufAcquisitionMetadata
            {
                SchemaVersion = GgufAcquisitionMetadata.CurrentSchemaVersion,
                RegistryRevision = "e2e",
                ModelName = destination.CanonicalModelName,
                Origin = destination.Origin,
                LocalFileName = destination.RelativeGgufPath,
                Quantization = destination.CanonicalQuant,
                WeightContentSha256 = sha,
                WeightSizeBytes = bytes.LongLength,
                WeightMemberFingerprint = "e2e-member",
                SourceDisplayName = Path.GetFileName(source.AbsolutePath),
                AcquiredAtUtc = DateTimeOffset.UnixEpoch,
                RegistryRepoId = destination.CanonicalModelName,
                RegistrySourceRevision = "sha256:" + sha,
                Role = GgufRole.Chat,
                ModelContentFingerprint = "e2e-promoted"
            };
            return new PreparedGgufImport
            {
                OperationId = "e2e",
                Destination = destination,
                TemporaryGgufPath = source.AbsolutePath + ".part",
                TemporarySidecarPath = source.AbsolutePath + ".json.part",
                RegistryEntry = entry,
                Sidecar = sidecar,
                WeightMemberFingerprint = "e2e-member",
                ModelContentFingerprint = "e2e-promoted"
            };
        }

        public Task<GgufImportCommitReceipt> CommitAsync(PreparedGgufImport preparedImport, CancellationToken cancellationToken)
        {
            _verdicts.Record(Stage.Promoted);
            return Task.FromResult(new GgufImportCommitReceipt
            {
                RegistryEntry = preparedImport.RegistryEntry,
                FinalGgufPath = preparedImport.RegistryEntry.LocalPath,
                FinalSidecarPath = preparedImport.RegistryEntry.LocalPath + ".xe-model.json",
                WeightMemberFingerprint = preparedImport.WeightMemberFingerprint,
                ModelContentFingerprint = preparedImport.ModelContentFingerprint
            });
        }

        public Task RollbackCommittedAsync(GgufImportCommitReceipt commitReceipt, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DiscardPreparedAsync(PreparedGgufImport preparedImport, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
