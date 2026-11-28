namespace XE_Local_AI_Engine.Client.Endpoints.Common;

public static partial class LocalApiRoutes
{
    /// <summary>The managed vLLM runtime (ADR 0025): one machine-global runtime, so the runtime routes are not id-scoped.</summary>
    public static class Vllm
    {
        public const string Status = "vllm/status";
        public const string RuntimeInstall = "vllm/runtime/install";
        public const string RuntimeCancel = "vllm/runtime/cancel";
        public const string Runtime = "vllm/runtime";

        /// <summary>A catalog model, addressed by its catalog id.</summary>
        public const string Model = "vllm/models/{id}";

        public const string ModelDownload = "vllm/models/{id}/download";

        /// <summary>Runs the per-node load test of a downloaded model; a pass offers it.</summary>
        public const string ModelVerify = "vllm/models/{id}/verify";

        /// <summary>Stops the managed vLLM server; <c>?force=true</c> stops it under a turn.</summary>
        public const string ServerStop = "vllm/server/stop";
    }
}
