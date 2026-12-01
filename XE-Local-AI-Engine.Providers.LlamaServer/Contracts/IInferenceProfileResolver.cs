namespace XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Resolves the llama-server launch arguments for a <c>(model, role, backend)</c> spawn — the seam through which a
///     persisted inference profile reaches the supervisor's single launch-spec builder.
/// </summary>
/// <remarks>
///     <strong>Dependency-inversion boundary:</strong> this interface is DEFINED here in <c>Providers.LlamaServer</c>
///     so the supervisor depends only on its own contract and never on <c>Client.Application</c>, preserving the
///     one-way <c>Application → Providers</c> arrow. The real DB-backed implementation, which reads frozen and explored
///     profiles and runs invalidation, lives in <c>Client.Application</c> and is DI-injected over
///     <see cref="Implementation.DefaultInferenceProfileResolver" />, which always explores so the supervisor self-satisfies.
/// </remarks>
public interface IInferenceProfileResolver
{
    /// <summary>
    ///     Returns the launch arguments to spawn <paramref name="modelName" /> in <paramref name="role" /> on the
    ///     resolved <paramref name="backend" />: a frozen/explored profile's replay args, or
    ///     <see cref="ResolvedLaunchArguments.Explore" /> when no usable profile exists.
    /// </summary>
    Task<ResolvedLaunchArguments> ResolveAsync(string modelName, ModelRole role, GpuVariant backend, CancellationToken ct);

    /// <summary>
    ///     The arguments a verification certifies: what <see cref="ResolveAsync" /> returns when no transient free-VRAM
    ///     pressure bypasses a frozen profile, read without side effects (a drifted profile is never demoted here).
    /// </summary>
    Task<ResolvedLaunchArguments> ResolveForVerificationAsync(string modelName, ModelRole role, GpuVariant backend, CancellationToken ct) =>
        ResolveAsync(modelName, role, backend, ct);

    /// <summary>
    ///     What capacity admission prices: <see cref="ResolveAsync" /> and the pressure-free arguments it stands in for, both
    ///     derived from ONE read of the profile, so a profile replaced in between can never pair with the other's decision.
    /// </summary>
    /// <remarks>This default reads twice; it serves resolvers without a profile store, whose answer cannot change.</remarks>
    async Task<AdmissionLaunchArguments> ResolveForAdmissionAsync(string modelName, ModelRole role, GpuVariant backend, CancellationToken ct)
    {
        var serving = await ResolveAsync(modelName, role, backend, ct).ConfigureAwait(false);
        return new AdmissionLaunchArguments
        {
            Serving = serving,
            PressureFree = serving.ExploreMode ? await ResolveForVerificationAsync(modelName, role, backend, ct).ConfigureAwait(false) : serving
        };
    }
}

/// <summary>One profile observation: the serving arguments and the pressure-free arguments an explore under free-VRAM pressure stands in for.</summary>
public sealed record AdmissionLaunchArguments
{
    public required ResolvedLaunchArguments Serving { get; init; }

    public required ResolvedLaunchArguments PressureFree { get; init; }

    /// <summary>Arguments no pressure can bypass: serving and pressure-free are the same.</summary>
    public static AdmissionLaunchArguments Unpressured(ResolvedLaunchArguments arguments) =>
        new()
        {
            Serving = arguments,
            PressureFree = arguments
        };
}
