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

        /// <summary>A catalog or added model, addressed by its id; <c>PATCH</c> edits an added model's settings.</summary>
        public const string Model = "vllm/models/{id}";

        /// <summary>Adds a Hugging Face repo the operator confirmed from an inspect.</summary>
        public const string CustomModels = "vllm/custom";

        public const string CustomModelSearch = "vllm/custom/search";

        /// <summary>The pre-check of a repo before it is added; it never fetches a weight byte.</summary>
        public const string CustomModelInspect = "vllm/custom/inspect";

        public const string ModelDownload = "vllm/models/{id}/download";

        /// <summary>Runs the per-node load test of a downloaded model; a pass offers it.</summary>
        public const string ModelVerify = "vllm/models/{id}/verify";

        /// <summary>Stops the managed vLLM server; <c>?force=true</c> stops it under a turn.</summary>
        public const string ServerStop = "vllm/server/stop";
    }
}
