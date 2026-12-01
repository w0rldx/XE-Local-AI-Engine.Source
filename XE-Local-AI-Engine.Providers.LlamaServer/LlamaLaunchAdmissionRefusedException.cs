namespace XE_Local_AI_Engine.Providers.LlamaServer;

/// <summary>A launch refused because another launch admission was in flight: transient, so nothing about the model failed.</summary>
/// <remarks>A <see cref="LlamaRuntimeException" />, so every existing runtime catch still handles it; the type lets the llama verification answer busy.</remarks>
public sealed class LlamaLaunchAdmissionRefusedException : LlamaRuntimeException
{
    /// <summary>Creates an admission refusal with a user-safe message.</summary>
    public LlamaLaunchAdmissionRefusedException(string sanitizedMessage)
        : base(sanitizedMessage)
    {
    }
}
