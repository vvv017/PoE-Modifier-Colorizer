using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace GgpkColorizer.Updates;

internal static class UpdatePackage
{
    private const string ManifestName = "update-manifest.json";
    private const int ManifestFormat = 1;
    private const int MaximumFiles = 4096;
    private const int MaximumArchiveEntries = MaximumFiles * 2 + 1;
    private const int MaximumManifestBytes = 2 * 1024 * 1024;
    private const long MaximumExtractedBytes = 1024L * 1024 * 1024;
    private static readonly string[] RequiredRootFiles =
    [
        "GgpkColorizer.exe",
        "GgpkColorizer.dll",
        "GgpkColorizer.deps.json",
        "GgpkColorizer.runtimeconfig.json",
        "coreclr.dll",
        "hostfxr.dll",
        "hostpolicy.dll",
        "System.Windows.Forms.dll",
    ];

    public static UpdateManifest Extract(string zipPath,
        string packageDirectory, Version expectedVersion,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageDirectory);
        ArgumentNullException.ThrowIfNull(expectedVersion);
        string package = UpdatePaths.Normalize(packageDirectory);
        if (Path.Exists(package))
        {
            throw new IOException(
                "The update package directory already exists and was retained.");
        }

        UpdatePaths.EnsureNoReparsePoints(zipPath);
        UpdatePaths.EnsureNoReparsePoints(package);
        using var zipStream = new FileStream(zipPath, FileMode.Open,
            FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.SequentialScan);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
        ArchiveContents contents = ReadArchive(archive, package,
            cancellationToken);
        ValidateExpectedVersion(contents.Manifest, expectedVersion);

        Directory.CreateDirectory(package);
        UpdatePaths.EnsureNoReparsePoints(package);
        WriteNewFile(UpdatePaths.SafeChild(package, ManifestName),
            contents.ManifestBytes);

        foreach (UpdateFile file in contents.Manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string destination = UpdatePaths.SafeChild(package, file.Path);
            string parent = Path.GetDirectoryName(destination)
                ?? throw new InvalidDataException("Invalid update file path.");
            Directory.CreateDirectory(parent);
            UpdatePaths.EnsureNoReparsePoints(parent);
            ExtractFile(contents.Files[file.Path], destination, file,
                cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return VerifyPayload(package, expectedVersion);
    }

    public static UpdateManifest VerifyPayload(string packageDirectory,
        Version expectedVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageDirectory);
        ArgumentNullException.ThrowIfNull(expectedVersion);
        string package = UpdatePaths.Normalize(packageDirectory);
        if (!Directory.Exists(package))
            throw new DirectoryNotFoundException("The update package is missing.");

        UpdatePaths.EnsureNoReparsePoints(package);
        UpdateManifest manifest = ReadManifest(package);
        ValidateExpectedVersion(manifest, expectedVersion);
        var expectedFiles = manifest.Files.ToDictionary(file => file.Path,
            StringComparer.OrdinalIgnoreCase);
        var foundFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool foundManifest = false;

        foreach (string path in UpdatePaths.FilesWithoutLinks(package))
        {
            UpdatePaths.EnsureNoReparsePoints(path);
            string relative = Path.GetRelativePath(package, path)
                .Replace(Path.DirectorySeparatorChar, '/');
            UpdatePaths.SafeChild(package, relative);

            if (relative.Equals(ManifestName,
                    StringComparison.OrdinalIgnoreCase))
            {
                if (relative != ManifestName || foundManifest)
                    throw new InvalidDataException("The update manifest path is invalid.");
                foundManifest = true;
                continue;
            }
            if (!expectedFiles.TryGetValue(relative, out UpdateFile? expected) ||
                relative != expected.Path || !foundFiles.Add(relative))
            {
                throw new InvalidDataException(
                    "The update package contains an unexpected file: " + relative);
            }

            long length = new FileInfo(path).Length;
            if (length != expected.Size)
            {
                throw new InvalidDataException(
                    "The update file size does not match: " + relative);
            }
            string sha256 = UpdatePaths.HashFile(path);
            if (!sha256.Equals(expected.Sha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "The update file digest does not match: " + relative);
            }
        }

        if (!foundManifest || foundFiles.Count != expectedFiles.Count)
            throw new InvalidDataException("The update package is incomplete.");

        VerifyDependencyPayload(package, manifest);
        VerifyAssemblyVersion(package, expectedVersion);
        VerifySelfContainedRuntimeConfig(package);
        return manifest;
    }

    public static UpdateManifest ReadManifest(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string root = UpdatePaths.Normalize(directory);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("The update directory is missing.");

        UpdatePaths.EnsureNoReparsePoints(root);
        string path = UpdatePaths.SafeChild(root, ManifestName);
        if (!File.Exists(path))
            throw new FileNotFoundException("The update manifest is missing.", path);
        byte[] json = ReadBoundedFile(path, MaximumManifestBytes);
        return ParseManifest(json, root);
    }

    private static ArchiveContents ReadArchive(ZipArchive archive,
        string packageDirectory, CancellationToken cancellationToken)
    {
        if (archive.Entries.Count > MaximumArchiveEntries)
            throw new InvalidDataException("The update archive has too many entries.");

        var files = new Dictionary<string, ZipArchiveEntry>(
            StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ZipArchiveEntry? manifestEntry = null;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArchivePath archivePath = ValidateArchiveEntry(entry,
                packageDirectory);
            if (!allPaths.Add(archivePath.Path))
            {
                throw new InvalidDataException(
                    "The update archive contains duplicate paths.");
            }
            if (archivePath.IsDirectory)
            {
                directories.Add(archivePath.Path);
                continue;
            }
            if (files.Count == MaximumFiles + 1)
                throw new InvalidDataException("The update archive has too many files.");
            files.Add(archivePath.Path, entry);
            if (archivePath.Path.Equals(ManifestName,
                    StringComparison.OrdinalIgnoreCase))
            {
                if (archivePath.Path != ManifestName)
                {
                    throw new InvalidDataException(
                        "The update manifest path is invalid.");
                }
                manifestEntry = entry;
            }
        }
        if (manifestEntry is null)
            throw new InvalidDataException("The update archive has no manifest.");

        byte[] manifestBytes = ReadBoundedEntry(manifestEntry,
            MaximumManifestBytes, cancellationToken);
        UpdateManifest manifest = ParseManifest(manifestBytes, packageDirectory);
        var manifestFiles = manifest.Files.ToDictionary(file => file.Path,
            StringComparer.OrdinalIgnoreCase);
        if (files.Count != manifestFiles.Count + 1)
        {
            throw new InvalidDataException(
                "The update archive contains files not listed in its manifest.");
        }

        foreach ((string path, ZipArchiveEntry entry) in files)
        {
            if (path == ManifestName)
                continue;
            if (!manifestFiles.TryGetValue(path, out UpdateFile? file) ||
                path != file.Path || entry.Length != file.Size)
            {
                throw new InvalidDataException(
                    "The update archive does not match its manifest: " + path);
            }
        }

        HashSet<string> allowedDirectories = ManifestDirectories(manifest);
        if (directories.Any(path => !allowedDirectories.Contains(path)))
        {
            throw new InvalidDataException(
                "The update archive contains an unexpected directory.");
        }
        foreach (string path in files.Keys)
            RejectFileAsParent(path, files);

        files.Remove(ManifestName);
        return new ArchiveContents(manifest, manifestBytes, files);
    }

    private static ArchivePath ValidateArchiveEntry(ZipArchiveEntry entry,
        string packageDirectory)
    {
        string rawPath = entry.FullName;
        if (string.IsNullOrEmpty(rawPath) || rawPath.Contains('\\'))
            throw new InvalidDataException("The update archive has an unsafe path.");

        bool isDirectory = rawPath.EndsWith('/');
        string path = isDirectory ? rawPath[..^1] : rawPath;
        UpdatePaths.SafeChild(packageDirectory, path);
        ValidateProtectedPath(path, allowRootManifest: true);
        ValidateEntryType(entry, isDirectory);
        if (isDirectory && entry.Length != 0)
            throw new InvalidDataException("An update directory contains file data.");
        return new ArchivePath(path, isDirectory);
    }

    private static void ValidateEntryType(ZipArchiveEntry entry,
        bool pathIsDirectory)
    {
        int attributes = entry.ExternalAttributes;
        int unixType = (attributes >> 16) & 0xF000;
        bool linked = (attributes & (int)FileAttributes.ReparsePoint) != 0 ||
            unixType == 0xA000;
        bool typedDirectory =
            (attributes & (int)FileAttributes.Directory) != 0 ||
            unixType == 0x4000;
        bool unsupportedUnixType = unixType != 0 && unixType != 0x4000 &&
            unixType != 0x8000;
        if (linked || unsupportedUnixType || typedDirectory != pathIsDirectory &&
            (typedDirectory || unixType != 0))
        {
            throw new InvalidDataException(
                "The update archive contains a link or special file.");
        }
    }

    private static UpdateManifest ParseManifest(byte[] json, string directory)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json,
                new JsonDocumentOptions { MaxDepth = 16 });
            Dictionary<string, JsonElement> root = StrictObject(
                document.RootElement, "Format", "Version", "Files");
            int format = RequiredInt32(root, "Format");
            if (format != ManifestFormat)
                throw new InvalidDataException("Unsupported update manifest format.");

            string versionText = RequiredString(root, "Version");
            Version version = UpdateVersion.Parse(versionText);
            if (versionText != version.ToString(3))
                throw new InvalidDataException("Invalid update manifest version.");

            JsonElement filesElement = Required(root, "Files",
                JsonValueKind.Array);
            if (filesElement.GetArrayLength() > MaximumFiles)
                throw new InvalidDataException("The update manifest has too many files.");

            var files = new List<UpdateFile>(filesElement.GetArrayLength());
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalSize = 0;
            foreach (JsonElement element in filesElement.EnumerateArray())
            {
                Dictionary<string, JsonElement> values = StrictObject(element,
                    "Path", "Size", "Sha256");
                string path = RequiredString(values, "Path");
                UpdatePaths.SafeChild(directory, path);
                ValidateProtectedPath(path, allowRootManifest: false);
                if (!paths.Add(path))
                    throw new InvalidDataException("Duplicate update manifest path.");

                long size = RequiredInt64(values, "Size");
                if (size < 0)
                    throw new InvalidDataException("Invalid update file size.");
                if (totalSize > MaximumExtractedBytes - size)
                    throw new InvalidDataException("The update payload is too large.");
                totalSize += size;

                string sha256 = RequiredString(values, "Sha256");
                if (!IsSha256(sha256))
                    throw new InvalidDataException("Invalid update file SHA-256.");
                files.Add(new UpdateFile(path, size, sha256.ToUpperInvariant()));
            }

            ValidateRequiredFiles(files);
            return new UpdateManifest(format, versionText, files);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The update manifest is malformed.",
                exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException("The update manifest is malformed.",
                exception);
        }
    }

    private static Dictionary<string, JsonElement> StrictObject(
        JsonElement element, params string[] expectedNames)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The update manifest has an invalid object.");

        var expected = expectedNames.ToHashSet(StringComparer.Ordinal);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!expected.Contains(property.Name) ||
                !values.TryAdd(property.Name, property.Value))
            {
                throw new InvalidDataException(
                    "The update manifest contains an unexpected property.");
            }
        }
        if (values.Count != expected.Count)
            throw new InvalidDataException("The update manifest is incomplete.");
        return values;
    }

    private static JsonElement Required(Dictionary<string, JsonElement> values,
        string name, JsonValueKind kind)
    {
        if (!values.TryGetValue(name, out JsonElement value) ||
            value.ValueKind != kind)
        {
            throw new InvalidDataException(
                "The update manifest has an invalid " + name + ".");
        }
        return value;
    }

    private static string RequiredString(
        Dictionary<string, JsonElement> values, string name)
    {
        string? value = Required(values, name, JsonValueKind.String).GetString();
        if (string.IsNullOrEmpty(value))
            throw new InvalidDataException("The update manifest has an empty " + name + ".");
        return value;
    }

    private static int RequiredInt32(
        Dictionary<string, JsonElement> values, string name)
    {
        JsonElement value = Required(values, name, JsonValueKind.Number);
        if (!value.TryGetInt32(out int result))
            throw new InvalidDataException("The update manifest has an invalid " + name + ".");
        return result;
    }

    private static long RequiredInt64(
        Dictionary<string, JsonElement> values, string name)
    {
        JsonElement value = Required(values, name, JsonValueKind.Number);
        if (!value.TryGetInt64(out long result))
            throw new InvalidDataException("The update manifest has an invalid " + name + ".");
        return result;
    }

    private static void ValidateProtectedPath(string path,
        bool allowRootManifest)
    {
        string[] segments = path.Split('/');
        if (segments[0].Equals("data", StringComparison.OrdinalIgnoreCase) ||
            segments.Any(segment =>
                segment.Equals(".git", StringComparison.OrdinalIgnoreCase)) ||
            segments.Any(segment =>
                segment.Equals("oo2core.dll", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException(
                "The update package contains a protected path: " + path);
        }

        bool namesManifest = segments.Any(segment =>
            segment.Equals(ManifestName, StringComparison.OrdinalIgnoreCase));
        bool isRootManifest = segments.Length == 1 && path == ManifestName;
        if (namesManifest && !(allowRootManifest && isRootManifest))
        {
            throw new InvalidDataException(
                "The update manifest cannot list itself.");
        }
    }

    private static void ValidateRequiredFiles(IReadOnlyList<UpdateFile> files)
    {
        var byPath = files.ToDictionary(file => file.Path,
            StringComparer.OrdinalIgnoreCase);
        foreach (string required in RequiredRootFiles)
        {
            if (!byPath.TryGetValue(required, out UpdateFile? file) ||
                file.Path != required || file.Size <= 0)
            {
                throw new InvalidDataException(
                    "The update manifest is missing " + required + ".");
            }
        }
    }

    private static HashSet<string> ManifestDirectories(UpdateManifest manifest)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (UpdateFile file in manifest.Files)
        {
            int separator = file.Path.IndexOf('/');
            while (separator >= 0)
            {
                directories.Add(file.Path[..separator]);
                separator = file.Path.IndexOf('/', separator + 1);
            }
        }
        return directories;
    }

    private static void RejectFileAsParent(string path,
        IReadOnlyDictionary<string, ZipArchiveEntry> files)
    {
        int separator = path.IndexOf('/');
        while (separator >= 0)
        {
            if (files.ContainsKey(path[..separator]))
            {
                throw new InvalidDataException(
                    "An update file is also used as a directory.");
            }
            separator = path.IndexOf('/', separator + 1);
        }
    }

    private static void ExtractFile(ZipArchiveEntry entry, string destination,
        UpdateFile expected, CancellationToken cancellationToken)
    {
        byte[] expectedDigest = Convert.FromHexString(expected.Sha256);
        byte[] buffer = new byte[128 * 1024];
        long total = 0;
        using Stream input = entry.Open();
        using var output = new FileStream(destination, FileMode.CreateNew,
            FileAccess.Write, FileShare.None, buffer.Length,
            FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = input.Read(buffer, 0, buffer.Length);
            if (read == 0)
                break;
            if (total > expected.Size - read)
                throw new InvalidDataException("An update file is larger than declared.");
            hash.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
            total += read;
        }
        output.Flush(flushToDisk: true);
        if (total != expected.Size)
            throw new InvalidDataException("An update file is incomplete.");
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
                expectedDigest))
        {
            throw new InvalidDataException(
                "An update file SHA-256 digest does not match: " + expected.Path);
        }
    }

    private static void VerifyAssemblyVersion(string package,
        Version expectedVersion)
    {
        string assemblyPath = UpdatePaths.SafeChild(package,
            "GgpkColorizer.dll");
        using FileStream stream = File.OpenRead(assemblyPath);
        using var reader = new PEReader(stream);
        if (!reader.HasMetadata)
            throw new InvalidDataException("GgpkColorizer.dll has no metadata.");
        MetadataReader metadata = reader.GetMetadataReader();
        if (!metadata.IsAssembly)
            throw new InvalidDataException("GgpkColorizer.dll is not an assembly.");

        Version actual = metadata.GetAssemblyDefinition().Version;
        Version expected = new(expectedVersion.Major, expectedVersion.Minor,
            expectedVersion.Build, 0);
        if (actual != expected)
        {
            throw new InvalidDataException(
                "The update assembly version does not match its release.");
        }
    }

    private static void VerifyDependencyPayload(string package,
        UpdateManifest manifest)
    {
        string path = UpdatePaths.SafeChild(package,
            "GgpkColorizer.deps.json");
        byte[] json = ReadBoundedFile(path, MaximumManifestBytes);
        var files = manifest.Files.ToDictionary(file => file.Path,
            StringComparer.OrdinalIgnoreCase);

        try
        {
            using JsonDocument document = JsonDocument.Parse(json,
                new JsonDocumentOptions { MaxDepth = 32 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("runtimeTarget",
                    out JsonElement runtimeTarget) ||
                runtimeTarget.ValueKind != JsonValueKind.Object ||
                !runtimeTarget.TryGetProperty("name", out JsonElement name) ||
                name.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(name.GetString()) ||
                !root.TryGetProperty("targets", out JsonElement targets) ||
                targets.ValueKind != JsonValueKind.Object ||
                !targets.TryGetProperty(name.GetString()!,
                    out JsonElement selectedTarget) ||
                selectedTarget.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException(
                    "The update dependency manifest has no runtime target.");
            }

            foreach (JsonProperty library in selectedTarget.EnumerateObject())
            {
                if (library.Value.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException(
                        "The update dependency manifest has an invalid library.");
                }
                VerifyDependencySection(package, files, library.Value,
                    "runtime");
                VerifyDependencySection(package, files, library.Value,
                    "native");
            }
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The update dependency manifest is malformed.", exception);
        }
    }

    private static void VerifyDependencySection(string package,
        IReadOnlyDictionary<string, UpdateFile> files, JsonElement library,
        string sectionName)
    {
        if (!library.TryGetProperty(sectionName, out JsonElement section))
            return;
        if (section.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                "The update dependency manifest has an invalid " +
                sectionName + " section.");
        }

        foreach (JsonProperty asset in section.EnumerateObject())
        {
            if (asset.Value.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException(
                    "The update dependency manifest has an invalid asset.");
            }
            string target = PublishedDependencyPath(asset.Name);
            UpdatePaths.SafeChild(package, target);
            ValidateProtectedPath(target, allowRootManifest: false);
            if (!files.TryGetValue(target, out UpdateFile? file) ||
                file.Path != target)
            {
                throw new InvalidDataException(
                    "The update package is missing dependency: " + target);
            }
        }
    }

    private static string PublishedDependencyPath(string assetPath)
    {
        if (string.IsNullOrWhiteSpace(assetPath) || assetPath.Contains('\\'))
            throw new InvalidDataException("Invalid update dependency path.");
        string[] segments = assetPath.Split('/');
        if (segments.Any(segment => segment.Length == 0 ||
            segment is "." or ".."))
        {
            throw new InvalidDataException("Invalid update dependency path.");
        }

        return segments[^1];
    }

    private static void VerifySelfContainedRuntimeConfig(string package)
    {
        string path = UpdatePaths.SafeChild(package,
            "GgpkColorizer.runtimeconfig.json");
        byte[] json = ReadBoundedFile(path, MaximumManifestBytes);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json,
                new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("runtimeOptions",
                    out JsonElement runtimeOptions) ||
                runtimeOptions.ValueKind != JsonValueKind.Object ||
                !runtimeOptions.TryGetProperty("includedFrameworks",
                    out JsonElement frameworks) ||
                frameworks.ValueKind != JsonValueKind.Array ||
                frameworks.GetArrayLength() == 0 ||
                runtimeOptions.TryGetProperty("framework", out _) ||
                runtimeOptions.TryGetProperty("frameworks", out _))
            {
                throw new InvalidDataException(
                    "The update is not a self-contained application.");
            }
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The update runtime configuration is malformed.", exception);
        }
    }

    private static void ValidateExpectedVersion(UpdateManifest manifest,
        Version expectedVersion)
    {
        if (expectedVersion.Build < 0 || expectedVersion.Revision > 0 ||
            manifest.Version != expectedVersion.ToString(3))
        {
            throw new InvalidDataException(
                "The update manifest version does not match the release.");
        }
    }

    private static byte[] ReadBoundedEntry(ZipArchiveEntry entry,
        int maximumBytes, CancellationToken cancellationToken)
    {
        if (entry.Length < 0 || entry.Length > maximumBytes)
            throw new InvalidDataException("The update manifest is too large.");
        using Stream input = entry.Open();
        using var output = new MemoryStream((int)entry.Length);
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = input.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                if (output.Length != entry.Length)
                {
                    throw new InvalidDataException(
                        "The update manifest archive entry is incomplete.");
                }
                return output.ToArray();
            }
            if (output.Length > maximumBytes - read)
                throw new InvalidDataException("The update manifest is too large.");
            output.Write(buffer, 0, read);
        }
    }

    private static byte[] ReadBoundedFile(string path, int maximumBytes)
    {
        UpdatePaths.EnsureNoReparsePoints(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        if (stream.Length > maximumBytes)
            throw new InvalidDataException("The update manifest is too large.");
        using var output = new MemoryStream((int)stream.Length);
        stream.CopyTo(output);
        return output.ToArray();
    }

    private static void WriteNewFile(string path, byte[] contents)
    {
        using var stream = new FileStream(path, FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        stream.Write(contents);
        stream.Flush(flushToDisk: true);
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private sealed record ArchiveContents(
        UpdateManifest Manifest,
        byte[] ManifestBytes,
        Dictionary<string, ZipArchiveEntry> Files);

    private readonly record struct ArchivePath(string Path, bool IsDirectory);
}
