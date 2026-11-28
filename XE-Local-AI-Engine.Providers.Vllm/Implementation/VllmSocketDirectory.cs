namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     The node-private <c>xe-vllm-&lt;node-hash&gt;</c> directory: the per-generation sockets plus the child's private HOME and
///     TMPDIR, under a short root because <c>sun_path</c> holds at most 107 bytes.
/// </summary>
/// <remarks>
///     The short root is <c>$XDG_RUNTIME_DIR</c> when it is this user's own 0700 directory, else <c>/tmp</c>. Before every spawn the
///     directory must lstat as a real directory owned by this uid with mode 0700; only then are stale sockets in it removed.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class VllmSocketDirectory
{
    /// <summary>The usable bytes of <c>sockaddr_un.sun_path</c> (108 with its terminator).</summary>
    internal const int MaxSocketPathBytes = 107;

    // vLLM names its ZMQ IPC sockets "<TMPDIR>/<uuid4>": the private TMPDIR must leave room for that name.
    private const int IpcNameBytes = 37;

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // statx(2), not stat(2): struct statx has one layout on every architecture (see DockerWorkspaceHostFiles).
    private const int AtFileDescriptorCurrentWorkingDirectory = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxTypeModeAndUid = 0x1 | 0x2 | 0x8;
    private const int StatxUserIdOffset = 20;
    private const int StatxModeOffset = 28;
    private const int StatxBufferBytes = 256;
    private const int FileTypeMask = 0xF000;
    private const int DirectoryType = 0x4000;
    private const int PermissionMask = 0xFFF;
    private const int OwnerOnlyMode = 0x1C0;

    private readonly uint _ownerUid;

    /// <param name="ownerUid">The uid the directory must belong to: this process's effective uid in production.</param>
    public VllmSocketDirectory(string shortRoot, string nodeDataRoot, uint ownerUid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shortRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeDataRoot);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(nodeDataRoot)));
        Root = Path.Combine(shortRoot, "xe-vllm-" + Convert.ToHexStringLower(hash, 0, 8));
        _ownerUid = ownerUid;
    }

    public string Root { get; }

    public string HomeDirectory => Path.Combine(Root, "home");

    public string TempDirectory => Path.Combine(Root, "tmp");

    public static VllmSocketDirectory ForNode(string nodeDataRoot)
    {
        var uid = geteuid();
        return new VllmSocketDirectory(ResolveShortRoot(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), uid), nodeDataRoot, uid);
    }

    /// <summary><paramref name="runtimeDirectory" /> when it is an absolute 0700 directory owned by <paramref name="uid" />, else <c>/tmp</c>.</summary>
    // S5443 flags "/tmp" as a race hazard; the directory made under it is re-verified owner-only before each use, so a planted one is refused.
    [SuppressMessage("Security Hotspot",
        "S5443:Using publicly writable directories is security-sensitive",
        Justification = "Only the parent; the xe-vllm directory under it is lstat-verified 0700 and owned by this uid before every spawn.")]
    internal static string ResolveShortRoot(string? runtimeDirectory, uint uid) =>
        runtimeDirectory is { Length: > 0 } && Path.IsPathFullyQualified(runtimeDirectory) && IsOwnerOnlyDirectory(runtimeDirectory, uid)
            ? runtimeDirectory
            : "/tmp";

    public string SocketPath(long generation) =>
        Path.Combine(Root, generation.ToString(CultureInfo.InvariantCulture) + ".sock");

    /// <summary>Removes a stopped generation's socket file; one that cannot be removed is left to the next <see cref="Prepare" />.</summary>
    public void RemoveSocket(long generation)
    {
        try
        {
            File.Delete(SocketPath(generation));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next spawn's Prepare removes every stale socket after verifying the directory.
        }
    }

    /// <summary>Creates and verifies the directory, removes stale sockets, creates HOME and TMPDIR, and returns the generation's socket path.</summary>
    /// <exception cref="VllmServerStartException">Refused: a path is too long, or the directory is a symlink, foreign-owned or not 0700.</exception>
    public string Prepare(long generation)
    {
        var socketPath = SocketPath(generation);
        if (Encoding.UTF8.GetByteCount(socketPath) > MaxSocketPathBytes
            || Encoding.UTF8.GetByteCount(TempDirectory) + IpcNameBytes > MaxSocketPathBytes)
        {
            throw Refusal("The vLLM socket path is longer than a Unix socket address allows.");
        }

        try
        {
            _ = Directory.CreateDirectory(Root, OwnerOnly);
        }
        catch (IOException)
        {
            // A dangling symlink or a file at the path: the check below names the refusal.
        }

        if (!IsOwnerOnlyDirectory(Root, _ownerUid))
        {
            throw Refusal("The vLLM socket directory is not a private directory of this user (a symlink, another owner or not mode 0700).");
        }

        foreach (var stale in Directory.EnumerateFiles(Root, "*.sock"))
        {
            File.Delete(stale);
        }

        _ = Directory.CreateDirectory(HomeDirectory, OwnerOnly);
        _ = Directory.CreateDirectory(TempDirectory, OwnerOnly);
        return socketPath;
    }

    /// <summary>lstat-based: a symlink, another owner, any mode but 0700 or an unreadable path is false.</summary>
    private static bool IsOwnerOnlyDirectory(string path, uint uid)
    {
        var pathBytes = new byte[Encoding.UTF8.GetByteCount(path) + 1];
        _ = Encoding.UTF8.GetBytes(path, pathBytes);
        var buffer = new byte[StatxBufferBytes];
        if (statx(AtFileDescriptorCurrentWorkingDirectory, pathBytes, AtSymlinkNoFollow, StatxTypeModeAndUid, buffer) != 0)
        {
            return false;
        }

        var mode = BitConverter.ToUInt16(buffer, StatxModeOffset);
        return (mode & FileTypeMask) == DirectoryType
               && (mode & PermissionMask) == OwnerOnlyMode
               && BitConverter.ToUInt32(buffer, StatxUserIdOffset) == uid;
    }

    private static VllmServerStartException Refusal(string message) =>
        new(message)
        {
            Failure = VllmServerStartFailure.Refused
        };

    // DllImport, not LibraryImport: the generated form needs AllowUnsafeBlocks on the whole project.
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int statx(int directoryFileDescriptor, byte[] pathname, int flags, uint mask, byte[] buffer);

    [DllImport("libc", EntryPoint = "geteuid")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern uint geteuid();
}
