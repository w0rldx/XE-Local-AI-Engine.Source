namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Globalization;
using System.Text.RegularExpressions;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>The interpreter arguments of <c>vllm serve</c>: the only place vLLM flag names live (ADR 0025 §5).</summary>
/// <remarks>
///     Never emitted: <c>--trust-remote-code</c>, <c>--host</c>, <c>--port</c>, <c>--api-key</c>, <c>--allowed-local-media-path</c>
///     and any LoRA flag. <c>--uds</c> is always present, so no TCP API listener exists (vLLM ignores host and port with it).
/// </remarks>
internal static partial class VllmServerArgumentBuilder
{
    internal const string CliModule = "vllm.entrypoints.cli.main";

    /// <summary>The one admitted media domain: under <c>.invalid</c> (RFC 6761), so it never resolves.</summary>
    internal const string RefusedMediaDomain = "xe-media.invalid";

    /// <exception cref="ArgumentException">A value is malformed or the memory share is above <see cref="VllmGpuMemoryUtilization.Maximum" />.</exception>
    public static IReadOnlyList<string> Build(VllmServerStartRequest request, string socketPath)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        if (!Path.IsPathFullyQualified(request.ModelDirectory))
        {
            throw new ArgumentException("The model directory must be an absolute path.", nameof(request));
        }

        RequireName(ServedModelNamePattern(), request.ServedModelName, "served model name");
        if (request.MaxModelLength <= 0 || request.MaxNumSeqs <= 0)
        {
            throw new ArgumentException("The context length and sequence count must be positive.", nameof(request));
        }

        if ((request.Switches & ~VllmServerSwitches.DisableFlashInferAutotune) != VllmServerSwitches.None)
        {
            throw new ArgumentException("The request carries an unknown launch switch.", nameof(request));
        }

        if (request.EnableAutoToolChoice && request.ToolCallParser is null)
        {
            throw new ArgumentException("Automatic tool choice needs a tool call parser.", nameof(request));
        }

        var utilization = VllmGpuMemoryUtilization.ComputeOrNull(request.GpuMemoryGiB, request.GpuMemoryTotalMiB)
                          ?? throw new ArgumentOutOfRangeException(nameof(request),
                              $"The model needs more than {VllmGpuMemoryUtilization.Maximum:P0} of the GPU, or the memory figures are not positive.");

        List<string> arguments =
        [
            "-I", "-B", "-m", CliModule, "serve", request.ModelDirectory,
            "--uds", socketPath,
            "--served-model-name", request.ServedModelName,
            "--max-model-len", request.MaxModelLength.ToString(CultureInfo.InvariantCulture),
            "--max-num-seqs", request.MaxNumSeqs.ToString(CultureInfo.InvariantCulture),
            "--gpu-memory-utilization", utilization.ToString("0.00", CultureInfo.InvariantCulture),
            // MediaConnector checks an http(s) host only when this list is non-empty, and decodes data: URIs before the check:
            // naming one unresolvable domain refuses every remote fetch while data-URI images still work (vLLM 0.34.0).
            "--allowed-media-domains", RefusedMediaDomain
        ];
        if (request.ReasoningParser is { } reasoningParser)
        {
            RequireName(ParserPattern(), reasoningParser, "reasoning parser");
            arguments.AddRange(["--reasoning-parser", reasoningParser]);
        }

        if (request.ToolCallParser is { } toolCallParser)
        {
            RequireName(ParserPattern(), toolCallParser, "tool call parser");
            arguments.AddRange(["--tool-call-parser", toolCallParser]);
        }

        if (request.EnableAutoToolChoice)
        {
            arguments.Add("--enable-auto-tool-choice");
        }

        if (request.Switches.HasFlag(VllmServerSwitches.DisableFlashInferAutotune))
        {
            arguments.Add("--disable-flashinfer-autotune");
        }

        return arguments;
    }

    private static void RequireName(Regex pattern, string? value, string what)
    {
        if (value is null || !pattern.IsMatch(value))
        {
            throw new ArgumentException($"The {what} is not a plain name.", nameof(value));
        }
    }

    [GeneratedRegex("^[a-z0-9_]{1,64}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ParserPattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ServedModelNamePattern();
}
