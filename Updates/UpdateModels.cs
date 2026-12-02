using System.Reflection;

namespace GgpkColorizer.Updates;

internal sealed record UpdateRelease(
    Version Version,
    string Tag,
    string Notes,
    Uri ReleaseUrl,
    Uri AssetUrl,
    long AssetSize,
    string Sha256);

internal sealed record StagedUpdate(
    string JobDirectory,
    string PackageDirectory,
    UpdateRelease Release);

internal sealed record UpdateManifest(
    int Format,
    string Version,
    IReadOnlyList<UpdateFile> Files);

internal sealed record UpdateFile(string Path, long Size, string Sha256);

internal static class UpdateVersion
{
    public static Version Current { get; } =
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);

    public static string Display => $"{Current.Major}.{Current.Minor}.{Current.Build}";

    public static Version Parse(string value)
    {
        string number = value.StartsWith('v') ? value[1..] : value;
        string[] parts = number.Split('.');
        if (parts.Length != 3 || parts.Any(part =>
            part.Length == 0 || part.Any(character => character is < '0' or > '9')) ||
            !Version.TryParse(number, out Version? parsed))
        {
            throw new InvalidDataException("Expected a stable version in X.Y.Z format.");
        }
        return new Version(parsed.Major, parsed.Minor, parsed.Build, 0);
    }
}
