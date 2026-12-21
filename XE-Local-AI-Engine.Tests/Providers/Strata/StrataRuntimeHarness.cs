namespace XE_Local_AI_Engine.Tests.Providers.Strata;

using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.ProcessSupervision.Contracts;
using XE_Local_AI_Engine.Providers.Strata.Implementation;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;

internal sealed class StrataRuntimeHarness : IAsyncDisposable
{
    internal const string Gpu = "GPU-00000000-1111-2222-3333-444444444444, 12.0, 32607, 621.47, 28000, 13";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TempDirectory _directory = new("xe-strata");
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _archive = Archive("file");
    private readonly GgufStoreTestInfrastructure.ScriptedHandler _handler;

    internal StrataRuntimeHarness(bool enableImport = true)
    {
        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        if (enableImport)
        {
            roots.Add("test", Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo()));
        }

        Store = new StrataStore(Path.Combine(_directory.Path, "strata"), new RuntimeProfileTrust(roots));
        var runner = Substitute.For<ISourceCommandRunner>();
        runner.RunAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<string>(), Arg.Any<Action<string>>(),
            Arg.Any<TimeSpan>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new SourceCommandResult
        {
            ExitCode = 0,
            StandardOutput = Gpu,
            StandardError = string.Empty
        });
        _handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = Respond?.Invoke() ?? new ByteArrayContent(_archive)
            });
        var clients = Substitute.For<IHttpClientFactory>();
        clients.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(_handler, disposeHandler: false));
        Space.GetAvailableFreeBytes(Store.Root).Returns(long.MaxValue);
        Service = new StrataRuntimeService(Store, new StrataHostProbe(runner, Store.Root), Space, TimeProvider.System,
            new StrataAssets(clients, NullLogger.Instance));
    }

    internal ReadOnlyMemory<byte> Download => _archive;
    internal int Requests => _handler.CallCount;
    internal Func<HttpContent>? Respond { get; set; }
    internal StrataRuntimeService Service { get; }
    internal StrataStore Store { get; }
    internal IFreeSpaceProbe Space { get; } = Substitute.For<IFreeSpaceProbe>();

    public async ValueTask DisposeAsync()
    {
        await Service.DisposeAsync();
        _handler.Dispose();
        _key.Dispose();
        _directory.Dispose();
    }

    internal static byte[] Archive(string name)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            using (var archive = new TarWriter(gzip))
                using (var stream = new MemoryStream("test"u8.ToArray()))
                {
                    archive.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
                    {
                        Mode = UnixFileMode.UserRead,
                        DataStream = stream
                    });
                }

        return buffer.ToArray();
    }

    internal string Catalog(int sequence, string? version, string? revoke = null, string runtime = RuntimeIds.Strata)
    {
        var released = version ?? "0.2.35";
        var fileSha = Convert.ToHexStringLower(SHA256.HashData("test"u8));
        var asset = new StrataProfile.Asset
        {
            Release = released,
            Version = "0.1.1",
            Bytes = _archive.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(_archive)),
            ExpandedBytes = 4,
            Files = 1,
            TreeSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{fileSha} 4 0 file\n")))
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new StrataProfile
        {
            Schema = 1,
            Platform = "linux-x64-cuda13-sm120",
            Abi = StrataProfile.RecipeAbi,
            Version = released,
            Control = asset,
            Engine = asset,
            Q4Lite = asset
        }, Json);
        var now = TimeProvider.System.GetUtcNow();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new SignedRuntimeCatalog
        {
            Schema = 1,
            RuntimeId = runtime,
            Sequence = sequence,
            IssuedAtUtc = now,
            ExpiresAtUtc = now.AddDays(1),
            LatestStable = "0.2.36",
            RecommendedId = version is null ? null : Convert.ToHexStringLower(SHA256.HashData(bytes)),
            RevokedIds = revoke is null ? [] : [revoke],
            Profiles = version is null ? [] : [bytes]
        }, Json);
        return JsonSerializer.Serialize(new
        {
            keyId = "test",
            payload,
            signature = _key.SignData(payload, HashAlgorithmName.SHA256)
        }, Json);
    }

    internal async Task<string> InstallAsync(int sequence = 1, string version = "0.2.35")
    {
        var catalog = Catalog(sequence, version);
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await Service.ImportAsync(catalog, CancellationToken.None)).Outcome);
        var id = AssertEx.NotNull((await Service.ListVersionsAsync(CancellationToken.None)).RecommendedId);
        AssertEx.Equal(RuntimeActionOutcome.Started, (await Service.InstallAsync(CancellationToken.None)).Outcome);
        await FinishAsync("Ready");
        AssertEx.Equal(id, Store.Read().Saved.ActiveId);
        return id;
    }

    internal async Task FinishAsync(string phase)
    {
        await Service.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        var progress = (await Service.GetStatusAsync(null, CancellationToken.None)).Install;
        AssertEx.Equal(phase, progress.Phase, progress.SanitizedError);
        AssertEx.False(progress.IsRunning);
    }
}
