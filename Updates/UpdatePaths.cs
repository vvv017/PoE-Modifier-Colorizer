using System.Security.Cryptography;

namespace GgpkColorizer.Updates;

internal static class UpdatePaths
{
    public static string InstalledDirectory => Normalize(AppContext.BaseDirectory);

    public static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public static string JobRoot(string installation)
    {
        string directory = Normalize(installation);
        string parent = Path.GetDirectoryName(directory)
            ?? throw new IOException("The application cannot update from a drive root.");
        return Path.Combine(parent, "." + Path.GetFileName(directory) + ".updates");
    }

    public static string CreateJobDirectory()
    {
        string root = JobRoot(InstalledDirectory);
        EnsureNoReparsePoints(root);
        Directory.CreateDirectory(root);
        string job = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(job);
        return job;
    }

    public static void ValidateJobDirectory(string job, string installation)
    {
        string normalized = Normalize(job);
        if (!string.Equals(Path.GetDirectoryName(normalized), JobRoot(installation),
                StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileName(normalized), "N", out _))
        {
            throw new InvalidDataException("Invalid update staging directory.");
        }
        EnsureNoReparsePoints(normalized);
        EnsureNoReparsePoints(installation);
    }

    public static string SafeChild(string directory, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Contains('\\') || relative.Contains(':'))
        {
            throw new InvalidDataException("Invalid update file path.");
        }
        foreach (string segment in relative.Split('/'))
        {
            string stem = segment.Split('.')[0];
            bool device = stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                    (stem[3] is >= '0' and <= '9' or '¹' or '²' or '³'));
            if (segment.Length == 0 || segment is "." or ".." ||
                segment.EndsWith('.') || segment.EndsWith(' ') || device ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new InvalidDataException("Unsafe update file path: " + relative);
            }
        }
        string root = Normalize(directory) + Path.DirectorySeparatorChar;
        string target = Path.GetFullPath(Path.Combine(directory, relative));
        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Update path leaves its directory.");
        EnsureNoReparsePoints(target);
        return target;
    }

    public static void EnsureNoReparsePoints(string path)
    {
        string? current = Normalize(path);
        while (current is not null)
        {
            if (Path.Exists(current) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Updates do not follow linked paths: " + current);
            }
            current = Path.GetDirectoryName(current);
        }
    }

    public static IEnumerable<string> FilesWithoutLinks(string directory)
    {
        EnsureNoReparsePoints(directory);
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Updates do not follow linked paths: " + entry);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (string file in FilesWithoutLinks(entry))
                    yield return file;
            }
            else
                yield return entry;
        }
    }

    public static string HashFile(string file)
    {
        using FileStream stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
