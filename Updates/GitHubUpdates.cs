using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace GgpkColorizer.Updates;

internal static class GitHubUpdates
{
    private const long MaximumAssetSize = 512L * 1024 * 1024;
    private const int MaximumApiBytes = 2 * 1024 * 1024;
    private const int MaximumNotesLength = 64 * 1024;
    private const int MaximumRedirects = 5;
    private const string RepositoryPath = "/vvv017/PoE-Modifier-Colorizer";
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);
    private static readonly Uri LatestReleaseUri = new(
        "https://api.github.com/repos/vvv017/PoE-Modifier-Colorizer/releases/latest");
    private static readonly HttpClient Client = CreateClient();

    public static async Task<UpdateRelease?> CheckAsync(
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(CheckTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                LatestReleaseUri);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using HttpResponseMessage response = await Client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;

            response.EnsureSuccessStatusCode();
            byte[] json = await ReadBoundedAsync(response.Content,
                MaximumApiBytes, timeout.Token).ConfigureAwait(false);
            return ParseRelease(json);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The GitHub update check timed out.");
        }
    }

    public static async Task<StagedUpdate> DownloadAsync(
        UpdateRelease release,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        ValidateRelease(release);
        string jobDirectory = UpdatePaths.CreateJobDirectory();
        string zipPath = UpdatePaths.SafeChild(jobDirectory, "update.zip");
        string packageDirectory = UpdatePaths.SafeChild(jobDirectory, "package");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(DownloadTimeout);

        try
        {
            using HttpResponseMessage response = await SendDownloadAsync(
                release, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long contentLength &&
                contentLength != release.AssetSize)
            {
                throw new InvalidDataException(
                    "The update download size does not match its release metadata.");
            }

            await DownloadFileAsync(response.Content, zipPath, release,
                progress, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The GitHub update download timed out.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        UpdatePaths.EnsureNoReparsePoints(zipPath);
        await Task.Run(() => UpdatePackage.Extract(zipPath, packageDirectory,
            release.Version, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        return new StagedUpdate(jobDirectory, packageDirectory, release);
    }

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false,
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "PoE-Modifier-Colorizer/" + UpdateVersion.Display);
        return client;
    }

    private static UpdateRelease? ParseRelease(byte[] json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json,
                new JsonDocumentOptions { MaxDepth = 32 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("GitHub returned an invalid release.");

            string tag = RequiredString(root, "tag_name");
            Version version = UpdateVersion.Parse(tag);
            string versionText = version.ToString(3);
            if (tag != versionText && tag != "v" + versionText)
            {
                throw new InvalidDataException(
                    "GitHub returned a non-canonical release version.");
            }
            if (RequiredBoolean(root, "draft") ||
                RequiredBoolean(root, "prerelease"))
            {
                throw new InvalidDataException(
                    "GitHub's latest release is not a stable release.");
            }
            if (version.CompareTo(UpdateVersion.Current) <= 0)
                return null;

            Uri releaseUrl = RequiredUri(root, "html_url");
            ValidateReleaseUri(releaseUrl, tag);
            string notes = OptionalString(root, "body");
            if (notes.Length > MaximumNotesLength)
                notes = notes[..MaximumNotesLength];

            string expectedName = AssetName(version);
            JsonElement assets = RequiredProperty(root, "assets",
                JsonValueKind.Array);
            JsonElement? selectedAsset = null;
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object ||
                    !asset.TryGetProperty("name", out JsonElement name) ||
                    name.ValueKind != JsonValueKind.String ||
                    name.GetString() != expectedName)
                {
                    continue;
                }
                if (selectedAsset is not null)
                {
                    throw new InvalidDataException(
                        "GitHub returned duplicate update assets.");
                }
                selectedAsset = asset;
            }
            if (selectedAsset is null)
            {
                throw new InvalidDataException(
                    "The release does not contain the required Windows update asset.");
            }

            JsonElement selected = selectedAsset.Value;
            long size = RequiredInt64(selected, "size");
            if (size <= 0 || size > MaximumAssetSize)
                throw new InvalidDataException("The update asset size is invalid.");

            Uri assetUrl = RequiredUri(selected, "browser_download_url");
            ValidateAssetUri(assetUrl, tag, expectedName);
            string sha256 = ParseDigest(RequiredString(selected, "digest"));

            return new UpdateRelease(version, tag, notes, releaseUrl, assetUrl,
                size, sha256);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "GitHub returned malformed release metadata.", exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException(
                "GitHub returned malformed release metadata.", exception);
        }
    }

    private static void ValidateRelease(UpdateRelease release)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (release.Version.Build < 0 || release.Version.Revision > 0)
            throw new InvalidDataException("The update version is invalid.");

        string versionText = release.Version.ToString(3);
        if (release.Tag != versionText && release.Tag != "v" + versionText)
            throw new InvalidDataException("The update tag is invalid.");
        if (release.AssetSize <= 0 || release.AssetSize > MaximumAssetSize)
            throw new InvalidDataException("The update asset size is invalid.");
        if (!IsSha256(release.Sha256))
            throw new InvalidDataException("The update SHA-256 digest is invalid.");

        ValidateReleaseUri(release.ReleaseUrl, release.Tag);
        ValidateAssetUri(release.AssetUrl, release.Tag,
            AssetName(release.Version));
    }

    private static async Task<HttpResponseMessage> SendDownloadAsync(
        UpdateRelease release,
        CancellationToken cancellationToken)
    {
        Uri current = release.AssetUrl;
        bool reachedAssetHost = false;
        int redirectCount = 0;

        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            HttpResponseMessage response = await Client.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!IsRedirect(response.StatusCode))
                return response;

            if (redirectCount == MaximumRedirects)
            {
                response.Dispose();
                throw new HttpRequestException(
                    "The update download exceeded its redirect limit.");
            }
            Uri? location = response.Headers.Location;
            response.Dispose();
            if (location is null)
                throw new HttpRequestException("The update redirect has no location.");

            Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
            reachedAssetHost = ValidateDownloadUri(next, release,
                reachedAssetHost);
            current = next;
            redirectCount++;
        }
    }

    private static bool ValidateDownloadUri(Uri uri, UpdateRelease release,
        bool reachedAssetHost)
    {
        ValidateSecureUri(uri);
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            if (reachedAssetHost)
            {
                throw new InvalidDataException(
                    "The update download redirected away from GitHub assets.");
            }
            ValidateAssetUri(uri, release.Tag, AssetName(release.Version));
            return false;
        }
        if (uri.Host.Equals("release-assets.githubusercontent.com",
                StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("objects.githubusercontent.com",
                StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidDataException("The update redirect URL is invalid.");
            return true;
        }
        throw new InvalidDataException(
            "The update download redirected to an untrusted host.");
    }

    private static async Task DownloadFileAsync(HttpContent content,
        string destination, UpdateRelease release, IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        byte[] expectedDigest = Convert.FromHexString(release.Sha256);
        byte[] buffer = new byte[128 * 1024];
        long total = 0;
        int lastProgress = -1;
        progress?.Report(0);

        await using Stream input = await content.ReadAsStreamAsync(
            cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(destination, FileMode.CreateNew,
            FileAccess.Write, FileShare.None, buffer.Length,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        while (true)
        {
            int read = await input.ReadAsync(buffer.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            if (total > release.AssetSize - read)
                throw new InvalidDataException("The update download is too large.");

            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
            total += read;
            int currentProgress = (int)(total * 99 / release.AssetSize);
            if (currentProgress != lastProgress)
            {
                progress?.Report(currentProgress);
                lastProgress = currentProgress;
            }
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);

        if (total != release.AssetSize)
            throw new InvalidDataException("The update download is incomplete.");
        byte[] actualDigest = hash.GetHashAndReset();
        if (!CryptographicOperations.FixedTimeEquals(actualDigest, expectedDigest))
            throw new InvalidDataException("The update SHA-256 digest does not match.");
        progress?.Report(100);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content,
        int maximumBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maximumBytes)
            throw new InvalidDataException("GitHub's release metadata is too large.");

        await using Stream stream = await content.ReadAsStreamAsync(
            cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                return output.ToArray();
            if (output.Length > maximumBytes - read)
                throw new InvalidDataException("GitHub's release metadata is too large.");
            output.Write(buffer, 0, read);
        }
    }

    private static JsonElement RequiredProperty(JsonElement parent, string name,
        JsonValueKind kind)
    {
        if (!parent.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind != kind)
        {
            throw new InvalidDataException(
                $"GitHub's release metadata is missing {name}.");
        }
        return value;
    }

    private static string RequiredString(JsonElement parent, string name)
    {
        string? value = RequiredProperty(parent, name,
            JsonValueKind.String).GetString();
        if (string.IsNullOrEmpty(value))
            throw new InvalidDataException($"GitHub returned an empty {name}.");
        return value;
    }

    private static string OptionalString(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return string.Empty;
        }
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"GitHub returned an invalid {name}.");
        return value.GetString() ?? string.Empty;
    }

    private static bool RequiredBoolean(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new InvalidDataException(
                $"GitHub's release metadata is missing {name}.");
        }
        return value.GetBoolean();
    }

    private static long RequiredInt64(JsonElement parent, string name)
    {
        JsonElement value = RequiredProperty(parent, name, JsonValueKind.Number);
        if (!value.TryGetInt64(out long result))
            throw new InvalidDataException($"GitHub returned an invalid {name}.");
        return result;
    }

    private static Uri RequiredUri(JsonElement parent, string name)
    {
        string value = RequiredString(parent, name);
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
            throw new InvalidDataException($"GitHub returned an invalid {name}.");
        return uri;
    }

    private static string ParseDigest(string digest)
    {
        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The update asset has no SHA-256 digest.");
        string sha256 = digest[prefix.Length..];
        if (!IsSha256(sha256))
            throw new InvalidDataException("The update SHA-256 digest is invalid.");
        return sha256.ToUpperInvariant();
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private static string AssetName(Version version) =>
        $"PoE-Modifier-Colorizer-{version.ToString(3)}-win-x64-update.zip";

    private static void ValidateReleaseUri(Uri uri, string tag)
    {
        ValidateSecureUri(uri);
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath != $"{RepositoryPath}/releases/tag/{tag}" ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidDataException("The GitHub release URL is invalid.");
        }
    }

    private static void ValidateAssetUri(Uri uri, string tag, string assetName)
    {
        ValidateSecureUri(uri);
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath !=
                $"{RepositoryPath}/releases/download/{tag}/{assetName}" ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidDataException("The GitHub update asset URL is invalid.");
        }
    }

    private static void ValidateSecureUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidDataException("The update URL is not secure.");
        }
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;
}
