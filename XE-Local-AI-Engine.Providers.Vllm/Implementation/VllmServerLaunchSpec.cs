namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Diagnostics;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>One resolved <c>vllm serve</c> launch: the venv interpreter run directly, its arguments, environment and socket.</summary>
/// <remarks>
///     The interpreter is the executable, never the <c>bin/vllm</c> shebang script, so the spawn receipt's realpath is the one
///     <c>/proc/&lt;pid&gt;/exe</c> reports and the receipt reap can match it.
/// </remarks>
internal sealed class VllmServerLaunchSpec
{
    private const string ModelPlaceholder = "<model>";
    private const string SocketPlaceholder = "<socket>";

    public required string InterpreterPath { get; init; }

    public required IReadOnlyList<string> Arguments { get; init; }

    public required IReadOnlyDictionary<string, string> Environment { get; init; }

    public required string WorkingDirectory { get; init; }

    public required string SocketPath { get; init; }

    public static VllmServerLaunchSpec Create(VllmServerStartRequest request,
        string interpreterPath,
        string socketPath,
        string homeDirectory,
        string tempDirectory,
        VllmRuntimeLayout layout,
        string wslLibraryDirectory)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new VllmServerLaunchSpec
        {
            InterpreterPath = interpreterPath,
            Arguments = VllmServerArgumentBuilder.Build(request, socketPath),
            Environment = VllmServerEnvironment.Build(interpreterPath, homeDirectory, tempDirectory, layout, request.GpuUuid, wslLibraryDirectory),
            WorkingDirectory = homeDirectory,
            SocketPath = socketPath
        };
    }

    /// <summary>The arguments with the model and socket paths as placeholders, then the environment's names; no node path appears.</summary>
    public static string Describe(VllmServerStartRequest request, string wslLibraryDirectory)
    {
        ArgumentNullException.ThrowIfNull(request);
        var arguments = VllmServerArgumentBuilder.Build(request, SocketPlaceholder)
                                                 .Select(argument => string.Equals(argument, request.ModelDirectory, StringComparison.Ordinal)
                                                     ? ModelPlaceholder
                                                     : argument);
        var names = VllmServerEnvironment.Build("<venv>/bin/python", "<home>", "<temp>", new VllmRuntimeLayout("<cache>", "<scripts>"),
            request.GpuUuid, wslLibraryDirectory).Keys;
        return string.Join('\n', arguments) + "\nenv:" + string.Join(',', names);
    }

    /// <summary>Fills <paramref name="startInfo" /> for a launch under <paramref name="setsidPath" />, replacing whatever environment it inherited.</summary>
    public void ApplyTo(ProcessStartInfo startInfo, string setsidPath)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        startInfo.FileName = setsidPath;
        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add(InterpreterPath);
        foreach (var argument in Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment.Clear();
        foreach (var (name, value) in Environment)
        {
            startInfo.Environment[name] = value;
        }

        startInfo.WorkingDirectory = WorkingDirectory;
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.RedirectStandardInput = false;
    }
}
