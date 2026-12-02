using System.Diagnostics;
using System.Text.Json;

namespace GgpkColorizer.Updates;

internal static class UpdateInstaller
{
    internal const string InstanceMutex = "Local\\PoEModifierColorizer";
    private const string JobFileName = "update-job.json";

    private sealed record UpdateJob(
        int Format,
        string Installation,
        int ParentId,
        long ParentStartedUtcTicks,
        string OriginalAssemblySha256,
        string Version,
        string ZipSha256,
        string Language);

    public static void Start(StagedUpdate staged, string language)
    {
        if (staged.Release.Version <= UpdateVersion.Current)
            throw new InvalidDataException("The selected update is not newer than this application.");
        string installation = UpdatePaths.InstalledDirectory;
        string jobDirectory = UpdatePaths.Normalize(staged.JobDirectory);
        UpdatePaths.ValidateJobDirectory(jobDirectory, installation);
        string package = Path.Combine(jobDirectory, "package");
        if (!string.Equals(package, UpdatePaths.Normalize(staged.PackageDirectory),
            StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Update payload does not match its job.");
        }
        ValidateInstallation(installation);
        UpdatePackage.VerifyPayload(package, staged.Release.Version);
        using Process current = Process.GetCurrentProcess();
        var job = new UpdateJob(1, installation, current.Id,
            current.StartTime.ToUniversalTime().Ticks,
            UpdatePaths.HashFile(Path.Combine(installation, "GgpkColorizer.dll")),
            staged.Release.Version.ToString(3), staged.Release.Sha256, language);
        string jobFile = UpdatePaths.SafeChild(jobDirectory, JobFileName);
        using (var stream = new FileStream(jobFile, FileMode.CreateNew, FileAccess.Write))
        {
            JsonSerializer.Serialize(stream, job);
            stream.Flush(flushToDisk: true);
        }
        string executable = Path.Combine(package, "GgpkColorizer.exe");
        WriteRecoveryCommand(jobDirectory, executable);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = jobDirectory,
        };
        start.ArgumentList.Add("--apply-update");
        start.ArgumentList.Add(jobDirectory);
        try
        {
            using Process helper = Process.Start(start)
                ?? throw new IOException("The update helper could not start.");
        }
        catch
        {
            File.Delete(jobFile);
            throw;
        }
    }

    public static void Run(string jobDirectory, bool recover)
    {
        UpdateJob? job = null;
        bool validatedJob = false;
        string? restart = null;
        string? failure = null;
        try
        {
            jobDirectory = UpdatePaths.Normalize(jobDirectory);
            UpdatePaths.EnsureNoReparsePoints(jobDirectory);
            string expectedPackage = Path.Combine(jobDirectory, "package");
            if (!string.Equals(UpdatePaths.InstalledDirectory, expectedPackage,
                StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Run the updater from its staged package.");
            }
            job = ReadJob(jobDirectory);
            UpdatePaths.ValidateJobDirectory(jobDirectory, job.Installation);
            validatedJob = true;
            using var jobLock = new FileStream(UpdatePaths.SafeChild(jobDirectory, "running.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            WaitForParent(job);
            using var instance = new Mutex(false, InstanceMutex);
            bool acquired;
            try { acquired = instance.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw new IOException("Close the application before applying or recovering an update.");
            try
            {
                if (recover)
                    RecoverMissingInstallation(jobDirectory, job);
                else
                    Apply(jobDirectory, job);
                restart = Path.Combine(job.Installation, "GgpkColorizer.exe");
            }
            finally
            {
                instance.ReleaseMutex();
            }
        }
        catch (Exception exception)
        {
            failure = exception.Message;
            if (validatedJob)
                TryWriteLog(jobDirectory, "failure.txt", exception.ToString());
            if (validatedJob && job is not null && Directory.Exists(job.Installation))
                restart = Path.Combine(job.Installation, "GgpkColorizer.exe");
        }

        if (restart is not null && File.Exists(restart))
        {
            try
            {
                using Process? process = Process.Start(new ProcessStartInfo(restart)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(restart),
                });
            }
            catch (Exception exception)
            {
                failure = (failure is null ? "" : failure + Environment.NewLine) + exception.Message;
                TryWriteLog(jobDirectory, "launch-failure.txt", exception.ToString());
            }
        }
        if (failure is not null)
        {
            string message = job?.Language == "en"
                ? "The update did not finish. Your previous installation and update files are retained."
                : "更新未完成。舊版與更新檔案已保留。";
            MessageBox.Show(message + Environment.NewLine + failure + Environment.NewLine +
                jobDirectory, "PoE Modifier Colorizer — Update / 更新",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static UpdateJob ReadJob(string directory)
    {
        string path = UpdatePaths.SafeChild(directory, JobFileName);
        if (new FileInfo(path).Length > 16 * 1024)
            throw new InvalidDataException("Update job is too large.");
        using FileStream stream = File.OpenRead(path);
        UpdateJob job = JsonSerializer.Deserialize<UpdateJob>(stream)
            ?? throw new InvalidDataException("Missing update job.");
        if (job.Format != 1 || job.ParentId <= 0 || job.ParentStartedUtcTicks <= 0 ||
            string.IsNullOrWhiteSpace(job.Installation) ||
            !string.Equals(UpdatePaths.Normalize(job.Installation), job.Installation,
                StringComparison.OrdinalIgnoreCase) ||
            UpdateVersion.Parse(job.Version) != UpdateVersion.Current)
        {
            throw new InvalidDataException("Unsupported update job or version.");
        }
        return job;
    }

    private static void WaitForParent(UpdateJob job)
    {
        Process parent;
        try { parent = Process.GetProcessById(job.ParentId); }
        catch (ArgumentException) { return; }
        using (parent)
        {
            if (parent.StartTime.ToUniversalTime().Ticks != job.ParentStartedUtcTicks)
                return;
            if (!parent.WaitForExit(120_000))
                throw new IOException("The application is still running. No files were replaced.");
        }
    }

    private static void Apply(string directory, UpdateJob job)
    {
        string package = Path.Combine(directory, "package");
        string candidate = Path.Combine(directory, "candidate");
        string previous = Path.Combine(directory, "previous");
        ValidateInstallation(job.Installation);
        if (!UpdatePaths.HashFile(Path.Combine(directory, "update.zip"))
            .Equals(job.ZipSha256, StringComparison.OrdinalIgnoreCase) ||
            !UpdatePaths.HashFile(Path.Combine(job.Installation, "GgpkColorizer.dll"))
            .Equals(job.OriginalAssemblySha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The selected package or installation changed. Check for updates again.");
        }
        if (Directory.Exists(candidate) || Directory.Exists(previous))
            throw new IOException("This update has already been attempted. Its recovery files were retained.");
        UpdateManifest manifest = UpdatePackage.VerifyPayload(package, UpdateVersion.Parse(job.Version));
        CopyInstallation(job.Installation, candidate);
        RemoveObsoleteFiles(job.Installation, candidate, manifest);
        foreach (UpdateFile file in manifest.Files)
        {
            string source = UpdatePaths.SafeChild(package, file.Path);
            string destination = UpdatePaths.SafeChild(candidate, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
            if (!UpdatePaths.HashFile(destination).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Update file copy could not be verified: " + file.Path);
        }
        File.Copy(Path.Combine(package, "update-manifest.json"),
            Path.Combine(candidate, "update-manifest.json"), overwrite: true);
        File.WriteAllText(UpdatePaths.SafeChild(directory, "recovery.txt"),
            "If interrupted with the application directory missing, run Recover-Update.cmd.\n" +
            "If the application directory exists, preserve its latest data before any manual rollback.\n" +
            "Installation: " + job.Installation + "\nPrevious: " + previous);

        Directory.Move(job.Installation, previous);
        try
        {
            Directory.Move(candidate, job.Installation);
        }
        catch
        {
            if (!Directory.Exists(job.Installation))
                Directory.Move(previous, job.Installation);
            throw;
        }
        TryWriteLog(directory, "installed.json", JsonSerializer.Serialize(new
        {
            job.Installation,
            job.Version,
            InstalledAtUtc = DateTimeOffset.UtcNow,
        }));
    }

    private static void CopyInstallation(string source, string destination)
    {
        string[] files = UpdatePaths.FilesWithoutLinks(source).ToArray();
        Directory.CreateDirectory(destination);
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            string target = UpdatePaths.SafeChild(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
            if (!UpdatePaths.HashFile(file).Equals(UpdatePaths.HashFile(target), StringComparison.Ordinal))
                throw new IOException("The latest installation could not be preserved: " + relative);
        }
    }

    private static void RemoveObsoleteFiles(string installation, string candidate, UpdateManifest next)
    {
        if (!File.Exists(Path.Combine(installation, "update-manifest.json")))
            return;
        UpdateManifest previous = UpdatePackage.ReadManifest(installation);
        var nextFiles = next.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (UpdateFile file in previous.Files)
        {
            if (!nextFiles.Contains(file.Path))
                File.Delete(UpdatePaths.SafeChild(candidate, file.Path));
        }
    }

    private static void ValidateInstallation(string installation)
    {
        UpdatePaths.EnsureNoReparsePoints(installation);
        if (!File.Exists(Path.Combine(installation, "GgpkColorizer.exe")) ||
            !File.Exists(Path.Combine(installation, "GgpkColorizer.dll")) ||
            File.Exists(Path.Combine(installation, "Content.ggpk")) ||
            Directory.EnumerateFiles(installation, "PathOfExile*.exe").Any())
        {
            throw new IOException("Update from the colorizer's own application folder, outside the game folder.");
        }
    }

    private static void RecoverMissingInstallation(string directory, UpdateJob job)
    {
        string previous = Path.Combine(directory, "previous");
        if (Directory.Exists(job.Installation))
            throw new IOException("The application folder exists. Preserve its latest data before a manual rollback.");
        ValidateInstallation(previous);
        _ = UpdatePaths.FilesWithoutLinks(previous).ToArray();
        Directory.Move(previous, job.Installation);
        TryWriteLog(directory, "recovered.txt", DateTimeOffset.UtcNow.ToString("O"));
    }

    private static void WriteRecoveryCommand(string directory, string executable)
    {
        string Quote(string value) => "\"" + value.Replace("%", "%%") + "\"";
        string command = "@echo off\r\nsetlocal DisableDelayedExpansion\r\n" +
            Quote(executable) + " --recover-update " + Quote(directory) + "\r\n";
        File.WriteAllText(UpdatePaths.SafeChild(directory, "Recover-Update.cmd"), command);
    }

    private static void TryWriteLog(string directory, string name, string text)
    {
        try
        {
            UpdatePaths.EnsureNoReparsePoints(directory);
            File.WriteAllText(UpdatePaths.SafeChild(directory, name), text);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
