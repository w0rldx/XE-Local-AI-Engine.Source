namespace XE_Local_AI_Engine.Client.Endpoints.Common;

public static partial class LocalApiRoutes
{
    /// <summary>The node's inference runtimes and their models: setup, search, add, download, launch options, verification and fit.</summary>
    /// <remarks>Model ids travel in bodies or queries as routing ids (<c>rt:{runtimeId}/{artifactKey}</c>); a model is deleted through <c>DELETE models/{modelName}</c>.</remarks>
    public static class Runtimes
    {
        public const string List = "runtimes";

        /// <summary>A management action on one runtime: <c>install</c>, <c>remove</c>, <c>cancel</c> or <c>stop</c> (<c>?force=true</c> interrupts a turn).</summary>
        public const string Action = "runtimes/{runtimeId}/{action}";

        public const string Versions = "runtimes/{runtimeId}/versions";
        public const string VersionImport = Versions + "/import";
        public const string VersionSelect = Versions + "/select";

        /// <summary>One search across every runtime, one section each, with the curated catalog merged per model.</summary>
        public const string Search = "runtimes/search";

        /// <summary>The pre-check of a repository on one runtime; it never fetches a weight byte.</summary>
        public const string Inspect = "runtimes/inspect";

        /// <summary><c>GET</c> lists the models of every runtime; <c>POST</c> adds a curated or inspected model and starts its download.</summary>
        public const string Models = "runtimes/models";

        /// <summary>Retries or resumes the download of a model the runtime kept the confirmed request for.</summary>
        public const string ModelDownload = "runtimes/models/download";

        public const string ModelCancel = "runtimes/models/cancel";

        /// <summary>Starts the per-node load test of a downloaded model.</summary>
        public const string ModelVerify = "runtimes/models/verify";

        /// <summary><c>GET</c> reads, <c>PUT</c> replaces and <c>DELETE</c> resets a model's typed launch options.</summary>
        public const string ModelOptions = "runtimes/models/options";

        public const string Fit = "runtimes/fit";
    }
}
