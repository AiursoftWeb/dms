using System.Formats.Tar;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Aiursoft.DMS.Contracts;

namespace Aiursoft.DMS.Workflows.Operations;

public static partial class DockerOperations
{
    private const uint GoModeDir = 1u << 31;
    private const uint GoModeSymlink = 1u << 27;
    private const uint GoOtherRead = 4u;
    private const uint GoOtherExecute = 1u;
    private const uint GoOtherReadExecute = GoOtherRead | GoOtherExecute;
    private const string RestrictedContainerExportHint = "dms machine docker filesystem export-as-root";

    internal static HttpClient ArchiveClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false,
        ConnectCallback = async (_, token) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try { await socket.ConnectAsync(new UnixDomainSocketEndPoint("/var/run/docker.sock"), token); return new NetworkStream(socket, ownsSocket: true); }
            catch { socket.Dispose(); throw; }
        }
    }) { BaseAddress = new Uri("http://docker/"), Timeout = TimeSpan.FromMinutes(10) };

    private static string ArchiveRoute(string container, string path) => "containers/" + container + "/archive?path=" + Uri.EscapeDataString(path);
    private sealed record ContainerPathStat(string Name, long Size, uint Mode, string? LinkTarget);
    private sealed record ContainerMount(string Type, string Source, string Destination);

    private static async Task<ContainerPathStat?> ContainerStatAsync(HttpClient http, string container, string path, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, ArchiveRoute(container, path));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        if (!response.Headers.TryGetValues("X-Docker-Container-Path-Stat", out var values)) throw new InvalidDataException("Docker did not provide path metadata.");
        return JsonSerializer.Deserialize<ContainerPathStat>(Convert.FromBase64String(values.Single()), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Invalid Docker path metadata.");
    }

    private static async Task<ContainerPathStat?> CheckContainerPathAsync(HttpClient http, string container, string path, bool allowMissingLeaf, CancellationToken token, bool requireOtherRead = false)
    {
        ContainerPathStat? leaf = null;
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
        {
            var stat = await ContainerStatAsync(http, container, current, token);
            if (stat == null)
            {
                if (current == path && allowMissingLeaf) continue;
                throw new FileNotFoundException("A container path component does not exist.");
            }
            if (!string.IsNullOrEmpty(stat.LinkTarget) || (stat.Mode & GoModeSymlink) != 0) throw new IOException("Container transfer through a symbolic link is refused.");
            if (current != path && (stat.Mode & GoModeDir) == 0) throw new IOException("A container path parent is not a directory.");
            if (requireOtherRead)
            {
                if (current != path)
                {
                    if ((stat.Mode & GoOtherExecute) == 0)
                        throw new IOException($"Cannot export through restricted container directory '{current}'. For restricted files, use '{RestrictedContainerExportHint}'.");
                }
                else if ((stat.Mode & GoModeDir) != 0)
                {
                    if ((stat.Mode & GoOtherReadExecute) != GoOtherReadExecute)
                        throw new IOException($"Cannot export restricted container directory '{path}'. For restricted files, use '{RestrictedContainerExportHint}'.");
                }
                else if ((stat.Mode & GoOtherRead) == 0)
                {
                    throw new IOException($"Cannot export restricted container file '{path}'. For restricted files, use '{RestrictedContainerExportHint}'.");
                }
            }
            if (current == path) leaf = stat;
        }
        return leaf;
    }

    private static async Task<string> ReceiveContainerPathAsync(HttpClient http, string container, string path, bool recursive,
        long maximum, string temporary, CancellationToken token, bool requireOtherRead = false)
    {
        var stat = await CheckContainerPathAsync(http, container, path, false, token, requireOtherRead) ?? throw new FileNotFoundException();
        if ((stat.Mode & GoModeDir) != 0 && !recursive) throw new IOException("Container directories require explicit recursive approval.");
        var archive = Path.Combine(temporary, "container.tar");
        using (var response = await http.GetAsync(ArchiveRoute(container, path), HttpCompletionOption.ResponseHeadersRead, token))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(token);
            await using var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write);
            var buffer = new byte[65536]; long length = 0; int count;
            while ((count = await source.ReadAsync(buffer, token)) > 0)
            {
                length += count; if (length > maximum) throw new IOException("Container archive exceeds the approved byte limit.");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
            }
        }
        var extracted = Path.Combine(temporary, "extracted"); Directory.CreateDirectory(extracted);
        await FilesystemOperations.ExtractDirectoryAsync(archive, extracted, maximum, token, requireOtherRead, RestrictedContainerExportHint);
        var entries = Directory.GetFileSystemEntries(extracted);
        if (entries.Length != 1) throw new InvalidDataException("Container archive did not contain exactly the requested path.");
        return entries[0];
    }

    private static ContainerMount[] ReadMounts(JsonElement containerInspect)
    {
        if (!containerInspect.TryGetProperty("Mounts", out var mounts) || mounts.ValueKind != JsonValueKind.Array)
            return [];
        List<ContainerMount> list = [];
        foreach (var mount in mounts.EnumerateArray())
        {
            var dest = mount.TryGetProperty("Destination", out var d) ? d.GetString() : null;
            var src = mount.TryGetProperty("Source", out var s) ? s.GetString() : null;
            if (string.IsNullOrEmpty(dest) || string.IsNullOrEmpty(src)) continue;
            var type = mount.TryGetProperty("Type", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            list.Add(new ContainerMount(type, src, dest));
        }
        return list.ToArray();
    }

    private static bool IsAtOrUnder(string path, string mountDestination)
    {
        if (mountDestination == "/") return path.StartsWith('/');
        var normalized = mountDestination.TrimEnd('/');
        return path.Equals(normalized, StringComparison.Ordinal) ||
               path.StartsWith(normalized + "/", StringComparison.Ordinal);
    }

    private static bool IsStrictlyUnder(string path, string parentPath)
    {
        if (parentPath == "/") return path.Length > 1 && path.StartsWith('/');
        var normalized = parentPath.TrimEnd('/');
        return path.StartsWith(normalized + "/", StringComparison.Ordinal);
    }

    private static ContainerMount? FindActiveMount(ContainerMount[] mounts, string containerPath) =>
        mounts.Where(m => IsAtOrUnder(containerPath, m.Destination))
            .OrderByDescending(m => m.Destination.TrimEnd('/').Length)
            .FirstOrDefault();

    private static string ResolveMountHostPath(ContainerMount mount, string containerPath)
    {
        var relative = Path.GetRelativePath(mount.Destination, containerPath);
        return relative == "." ? Path.GetFullPath(mount.Source) : Path.GetFullPath(Path.Combine(mount.Source, relative));
    }

    private static void CheckHostMountPath(ContainerMount mount, string hostPath, OperationHost host, bool requireOtherRead)
    {
        FilesystemOperations.RequirePublicContentPath(hostPath);
        if (!requireOtherRead || !OperatingSystem.IsLinux()) return;

        var physicalPath = Path.GetFullPath(host.FilePath(hostPath));
        var hostRoot = Path.GetFullPath(host.FilePath("/"));
        if (File.Exists(physicalPath) || Directory.Exists(physicalPath))
        {
            var mode = File.GetUnixFileMode(physicalPath);
            if (Directory.Exists(physicalPath))
            {
                if ((mode & (UnixFileMode.OtherRead | UnixFileMode.OtherExecute)) != (UnixFileMode.OtherRead | UnixFileMode.OtherExecute))
                    throw new IOException($"Cannot export restricted container mount source '{hostPath}'. For restricted files, use '{RestrictedContainerExportHint}'.");
            }
            else if ((mode & UnixFileMode.OtherRead) == 0)
            {
                throw new IOException($"Cannot export restricted container mount source '{hostPath}'. For restricted files, use '{RestrictedContainerExportHint}'.");
            }
        }

        if (mount.Type == "bind" || !mount.Source.StartsWith("/var/lib/docker/", StringComparison.Ordinal))
        {
            for (var parent = Path.GetDirectoryName(physicalPath); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            {
                if (Directory.Exists(parent))
                {
                    var parentMode = File.GetUnixFileMode(parent);
                    if ((parentMode & UnixFileMode.OtherExecute) == 0)
                        throw new IOException($"Cannot export restricted container mount source '{hostPath}'. For restricted files, use '{RestrictedContainerExportHint}'.");
                }
                if (string.Equals(parent, hostRoot, StringComparison.Ordinal)) break;
            }
        }
    }

    private static void CheckContainerMountSources(ContainerMount[] mounts, string containerPath, OperationHost host, bool requireOtherRead)
    {
        var active = FindActiveMount(mounts, containerPath);
        if (active != null)
            CheckHostMountPath(active, ResolveMountHostPath(active, containerPath), host, requireOtherRead);

        foreach (var child in mounts.Where(m => IsStrictlyUnder(m.Destination, containerPath)))
            CheckHostMountPath(child, Path.GetFullPath(child.Source), host, requireOtherRead);
    }

    private static void CheckExtractedContainerMountEntries(ContainerMount[] mounts, string containerRootPath, string extractedSource, OperationHost host, bool requireOtherRead)
    {
        if (mounts.Length == 0) return;

        IEnumerable<string> items = Directory.Exists(extractedSource)
            ? [extractedSource, .. Directory.EnumerateFileSystemEntries(extractedSource, "*", SearchOption.AllDirectories)]
            : [extractedSource];

        foreach (var item in items)
        {
            var containerPath = item == extractedSource
                ? containerRootPath
                : containerRootPath.TrimEnd('/') + "/" + Path.GetRelativePath(extractedSource, item).Replace('\\', '/');
            var active = FindActiveMount(mounts, containerPath);
            if (active != null)
                CheckHostMountPath(active, ResolveMountHostPath(active, containerPath), host, requireOtherRead);
        }
    }

    private static void MakeStagedExportReadable(string directory)
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
        {
            if (Directory.Exists(entry))
                File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            else if (File.Exists(entry))
                File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        }
    }

    public static Task<OperationResult> FilesystemExportAsync(MachineWorkflowContext context, ContainerExportInput input, AgentEnvironment agent, CancellationToken token) =>
        FilesystemExportCoreAsync(context, input, agent, requireOtherRead: true, token);

    public static Task<OperationResult> FilesystemExportAsRootAsync(MachineWorkflowContext context, ContainerExportInput input, AgentEnvironment agent, CancellationToken token) =>
        FilesystemExportCoreAsync(context, input, agent, requireOtherRead: false, token);

    private static async Task<OperationResult> FilesystemExportCoreAsync(MachineWorkflowContext context, ContainerExportInput input, AgentEnvironment agent, bool requireOtherRead, CancellationToken token)
    {
        input.Validate();
        var host = OperationOutput.Host(agent);
        var details = await ReadContainerAsync(context, input.Container, agent, token);
        var mounts = ReadMounts(details);
        CheckContainerMountSources(mounts, input.Path, host, requireOtherRead);
        using var http = host.CreateDockerClient();
        var temporary = SafeOperationPaths.TemporaryDirectory();
        try
        {
            var source = await ReceiveContainerPathAsync(http, input.Container, input.Path, input.Recursive, input.MaxBytes, temporary, token, requireOtherRead);
            CheckExtractedContainerMountEntries(mounts, input.Path, source, host, requireOtherRead);
            if (requireOtherRead)
            {
                if (OperatingSystem.IsLinux())
                {
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    MakeStagedExportReadable(temporary);
                }
                return await context.CallAsync(OperationsWorkflows.FilesystemExport, new ExportPathInput(source, input.Recursive, input.MaxBytes), token);
            }
            return await FilesystemOperations.ExportCoreAsync(context, new ExportPathInput(source, input.Recursive, input.MaxBytes), agent, requireOtherRead: false, token);
        }
        finally { Directory.Delete(temporary, true); }
    }

    public static async Task<OperationResult> FilesystemCpFromAsync(MachineWorkflowContext context, ContainerCopyInput input, AgentEnvironment agent, CancellationToken token)
    {
        input.Validate(); SafeOperationPaths.Check(input.Destination);
        var host = OperationOutput.Host(agent);
        await ReadContainerAsync(context, input.Container, agent, token);
        using var http = host.CreateDockerClient(); var temporary = SafeOperationPaths.TemporaryDirectory();
        try
        {
            var source = await ReceiveContainerPathAsync(http, input.Container, input.Source, input.Recursive, 1073741824, temporary, token);
            return await context.CallAsync(OperationsWorkflows.FilesystemCp, new CopyPathInput(source, input.Destination, input.Recursive, input.Overwrite), token);
        }
        finally { Directory.Delete(temporary, true); }
    }

    public static async Task<OperationResult> FilesystemCpToAsync(MachineWorkflowContext context, ContainerCopyInput input, AgentEnvironment agent, CancellationToken token)
    {
        input.Validate(); SafeOperationPaths.Check(input.Source);
        var host = OperationOutput.Host(agent);
        await ReadContainerAsync(context, input.Container, agent, token);
        await FilesystemOperations.ValidateTransferTreeAsync(context, input.Source, agent, token);
        if (Directory.Exists(input.Source) && !input.Recursive) throw new IOException("Directory copy requires explicit recursive approval.");
        using var http = host.CreateDockerClient();
        var target = await CheckContainerPathAsync(http, input.Container, input.Destination, true, token);
        if (target != null && !input.Overwrite) throw new IOException("The container destination already exists; overwrite was not approved.");
        var parent = Path.GetDirectoryName(input.Destination)!; var name = Path.GetFileName(input.Destination);
        var temporary = SafeOperationPaths.TemporaryDirectory(); var started = false;
        try
        {
            var archive = Path.Combine(temporary, "upload.tar");
            await BuildContainerArchiveAsync(input.Source, name, archive, temporary, token);
            if (new FileInfo(archive).Length > 1073741824) throw new IOException("Container transfer archive exceeds one GiB.");
            token.ThrowIfCancellationRequested();
            await using var file = File.OpenRead(archive);
            using var content = new StreamContent(file);
            using var request = new HttpRequestMessage(HttpMethod.Put, ArchiveRoute(input.Container, parent) + "&noOverwriteDirNonDir=1");
            request.Content = content;
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-tar");
            started = true;
            using var response = await http.SendAsync(request, token); response.EnsureSuccessStatusCode();
            var after = await CheckContainerPathAsync(http, input.Container, input.Destination, false, token);
            if (after == null) throw new IOException("Container destination was not confirmed after extraction.");
            return await OperationOutput.ReportAsync(context, "Host path copied into the container; approved directory overwrite merges entries and does not remove unrelated entries.", new { input.Container, input.Source, input.Destination, input.Overwrite, after.Size });
        }
        catch (Exception exception) when (started && exception is HttpRequestException or IOException or OperationCanceledException)
        {
            await context.TraceAsync("Container extraction may have partially changed the destination. Verify before another request.", "error");
            throw new WorkflowNeedsVerificationException(context.Id);
        }
        finally { Directory.Delete(temporary, true); }
    }

    private static async Task BuildContainerArchiveAsync(string source, string name, string archive, string temporary, CancellationToken token)
    {
        await using var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write);
        await using var writer = new TarWriter(output, leaveOpen: true);
        if (!Directory.Exists(source))
        {
            if (new FileInfo(source).Length > 1073741824) throw new IOException("Container copy is limited to one GiB.");
            await using var data = File.OpenRead(source);
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite }, token);
            return;
        }
        var packed = Path.Combine(temporary, "tree.tar");
        await FilesystemOperations.PackDirectoryAsync(source, packed, 1073741824, token);
        await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, name) { Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute }, token);
        await using var input = File.OpenRead(packed); await using var reader = new TarReader(input); TarEntry? entry;
        while ((entry = await reader.GetNextEntryAsync(cancellationToken: token)) != null)
        {
            entry.Name = name + "/" + entry.Name; entry.Mode &= UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            await writer.WriteEntryAsync(entry, token);
        }
    }
}
