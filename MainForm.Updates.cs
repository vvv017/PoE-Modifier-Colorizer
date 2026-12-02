using System.Drawing;
using GgpkColorizer.Updates;

namespace GgpkColorizer;

public sealed partial class MainForm
{
    private readonly ToolStripStatusLabel _applicationUpdateStatus = new()
    {
        IsLink = true,
        TextAlign = ContentAlignment.MiddleRight,
    };
    private readonly CancellationTokenSource _applicationUpdateLifetime = new();
    private CancellationTokenSource? _applicationUpdateCheckCancellation;
    private UpdateRelease? _availableApplicationUpdate;
    private UpdateRelease? _downloadingApplicationUpdate;
    private StagedUpdate? _stagedApplicationUpdate;
    private string? _applicationUpdateCheckError;
    private string? _applicationUpdateActionError;
    private int? _applicationUpdateDownloadPercent;
    private bool _applicationUpdateCheckCompleted;
    private bool _applicationUpdateCheckInProgress;
    private bool _applicationUpdateClosed;
    private bool _preparingApplicationUpdate;

    private void WireApplicationUpdateEvents()
    {
        _applicationUpdateStatus.Click += async (_, _) =>
            await HandleApplicationUpdateClickAsync();
        Shown += async (_, _) =>
            await CheckForApplicationUpdatesAsync(showErrors: false);
        FormClosed += (_, _) => _applicationUpdateLifetime.Dispose();
    }

    private async Task HandleApplicationUpdateClickAsync()
    {
        if (!CanBeginApplicationUpdateAction())
            return;

        if (_stagedApplicationUpdate is not null)
        {
            await ConfirmRestartForApplicationUpdateAsync(_stagedApplicationUpdate);
            return;
        }

        if (_availableApplicationUpdate is not null)
        {
            await ConfirmDownloadApplicationUpdateAsync(_availableApplicationUpdate);
            return;
        }

        await CheckForApplicationUpdatesAsync(showErrors: true);
    }

    private async Task CheckForApplicationUpdatesAsync(bool showErrors)
    {
        if (!CanBeginApplicationUpdateAction())
            return;

        var request = CancellationTokenSource.CreateLinkedTokenSource(
            _applicationUpdateLifetime.Token);
        CancellationTokenSource? previous = _applicationUpdateCheckCancellation;
        _applicationUpdateCheckCancellation = request;
        previous?.Cancel();
        _applicationUpdateCheckInProgress = true;
        _applicationUpdateCheckError = null;
        RefreshApplicationUpdateStatus();

        try
        {
            UpdateRelease? release = await GitHubUpdates.CheckAsync(request.Token);
            if (!IsCurrentApplicationUpdateCheck(request))
                return;

            _availableApplicationUpdate = release;
            _applicationUpdateCheckCompleted = true;
            _applicationUpdateCheckError = null;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!IsCurrentApplicationUpdateCheck(request))
                return;

            _applicationUpdateCheckError = string.Format(
                _text["appUpdate.checkFailedDetail"],
                exception.Message);
            if (showErrors && !_busy && !_writing)
                ShowApplicationUpdateError(_applicationUpdateCheckError);
        }
        finally
        {
            if (ReferenceEquals(_applicationUpdateCheckCancellation, request))
            {
                _applicationUpdateCheckCancellation = null;
                _applicationUpdateCheckInProgress = false;
                RefreshApplicationUpdateStatus();
            }
            request.Dispose();
        }
    }

    private async Task ConfirmDownloadApplicationUpdateAsync(UpdateRelease release)
    {
        if (!CanBeginApplicationUpdateAction() ||
            !ReferenceEquals(_availableApplicationUpdate, release))
        {
            return;
        }

        string version = DisplayUpdateVersion(release.Version);
        string notes = FormatApplicationUpdateNotes(release);
        DialogResult confirmation = MessageBox.Show(
            this,
            string.Format(_text["appUpdate.downloadConfirm"], version, notes),
            _text["appUpdate.downloadTitle"],
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button2);
        if (confirmation != DialogResult.Yes || !CanBeginApplicationUpdateAction())
            return;

        _applicationUpdateActionError = null;
        StagedUpdate? downloaded = null;
        await RunExclusiveAsync(writing: false, async cancellationToken =>
        {
            _downloadingApplicationUpdate = release;
            _applicationUpdateDownloadPercent = 0;
            ReportApplicationUpdateDownloadProgress(release, 0, cancellationToken);
            try
            {
                var progress = new Progress<int>(percent =>
                    ReportApplicationUpdateDownloadProgress(
                        release,
                        percent,
                        cancellationToken));
                StagedUpdate staged = await GitHubUpdates.DownloadAsync(
                    release,
                    progress,
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (_applicationUpdateClosed || _closePending || IsDisposed || Disposing)
                    return;

                _stagedApplicationUpdate = staged;
                downloaded = staged;
                SetStatus(string.Format(
                    _text["appUpdate.downloadReadyStatus"],
                    version));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _applicationUpdateActionError = string.Format(
                    _text["appUpdate.downloadFailed"],
                    exception.Message);
                throw new InvalidOperationException(
                    _applicationUpdateActionError,
                    exception);
            }
            finally
            {
                _downloadingApplicationUpdate = null;
                _applicationUpdateDownloadPercent = null;
                RefreshApplicationUpdateStatus();
            }
        });

        if (downloaded is not null &&
            ReferenceEquals(_stagedApplicationUpdate, downloaded) &&
            CanBeginApplicationUpdateAction())
        {
            await ConfirmRestartForApplicationUpdateAsync(downloaded);
        }
    }

    private async Task ConfirmRestartForApplicationUpdateAsync(StagedUpdate staged)
    {
        if (!CanBeginApplicationUpdateAction() ||
            !ReferenceEquals(_stagedApplicationUpdate, staged))
        {
            return;
        }

        string version = DisplayUpdateVersion(staged.Release.Version);
        DialogResult confirmation = MessageBox.Show(
            this,
            string.Format(_text["appUpdate.restartConfirm"], version),
            _text["appUpdate.restartTitle"],
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button2);
        if (confirmation != DialogResult.Yes || !CanBeginApplicationUpdateAction())
            return;

        bool installerStarted = false;
        _applicationUpdateActionError = null;
        await RunExclusiveAsync(writing: true, async cancellationToken =>
        {
            if (cancellationToken.IsCancellationRequested ||
                _applicationUpdateClosed ||
                _closePending ||
                IsDisposed ||
                Disposing)
            {
                return;
            }

            _preparingApplicationUpdate = true;
            RefreshApplicationUpdateStatus();
            SetStatus(string.Format(_text["appUpdate.preparingStatus"], version));
            try
            {
                string language = _controller.Settings.Language;
                await Task.Run(() => UpdateInstaller.Start(staged, language));
                installerStarted = true;
                if (!_closePending)
                    SetStatus(_text["appUpdate.restartingStatus"]);
            }
            catch (Exception exception)
            {
                _applicationUpdateActionError = string.Format(
                    _text["appUpdate.startFailed"],
                    exception.Message);
                if (_closePending)
                    return;
                throw new InvalidOperationException(
                    _applicationUpdateActionError,
                    exception);
            }
            finally
            {
                _preparingApplicationUpdate = false;
                RefreshApplicationUpdateStatus();
            }
        });

        if (installerStarted && !_closePending && !IsDisposed && !Disposing)
            Close();
    }

    private void ReportApplicationUpdateDownloadProgress(
        UpdateRelease release,
        int percent,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested ||
            _applicationUpdateClosed ||
            _closePending ||
            IsDisposed ||
            Disposing ||
            !ReferenceEquals(_downloadingApplicationUpdate, release))
        {
            return;
        }

        _applicationUpdateDownloadPercent = Math.Clamp(percent, 0, 100);
        string message = string.Format(
            _text["appUpdate.downloading"],
            DisplayUpdateVersion(release.Version),
            _applicationUpdateDownloadPercent);
        _applicationUpdateStatus.Text = message;
        _applicationUpdateStatus.ToolTipText = message;
        _applicationUpdateStatus.AccessibleName = message;
        SetStatus(message);
    }

    private void RefreshApplicationUpdateStatus()
    {
        if (_applicationUpdateClosed || IsDisposed || Disposing)
            return;

        string current = UpdateVersion.Display;
        string text;
        string? tooltip = null;
        if (_preparingApplicationUpdate && _stagedApplicationUpdate is not null)
        {
            text = string.Format(
                _text["appUpdate.preparing"],
                current,
                DisplayUpdateVersion(_stagedApplicationUpdate.Release.Version));
        }
        else if (_downloadingApplicationUpdate is not null &&
            _applicationUpdateDownloadPercent is not null)
        {
            text = string.Format(
                _text["appUpdate.downloading"],
                DisplayUpdateVersion(_downloadingApplicationUpdate.Version),
                _applicationUpdateDownloadPercent);
        }
        else if (_stagedApplicationUpdate is not null)
        {
            text = string.Format(
                _text["appUpdate.ready"],
                current,
                DisplayUpdateVersion(_stagedApplicationUpdate.Release.Version));
            tooltip = _applicationUpdateActionError;
        }
        else if (_applicationUpdateCheckInProgress)
        {
            text = string.Format(_text["appUpdate.checking"], current);
        }
        else if (_applicationUpdateActionError is not null &&
            _availableApplicationUpdate is not null)
        {
            text = string.Format(
                _text["appUpdate.retry"],
                current,
                DisplayUpdateVersion(_availableApplicationUpdate.Version));
            tooltip = _applicationUpdateActionError;
        }
        else if (_availableApplicationUpdate is not null)
        {
            text = string.Format(
                _text["appUpdate.available"],
                current,
                DisplayUpdateVersion(_availableApplicationUpdate.Version));
        }
        else if (_applicationUpdateCheckError is not null)
        {
            text = string.Format(_text["appUpdate.checkFailed"], current);
            tooltip = _applicationUpdateCheckError;
        }
        else if (_applicationUpdateCheckCompleted)
        {
            text = string.Format(_text["appUpdate.none"], current);
        }
        else
        {
            text = string.Format(_text["appUpdate.check"], current);
        }

        _applicationUpdateStatus.Text = text;
        _applicationUpdateStatus.ToolTipText = tooltip ?? text;
        _applicationUpdateStatus.AccessibleName = text;
        _applicationUpdateStatus.Enabled = CanBeginApplicationUpdateAction() &&
            !_applicationUpdateCheckInProgress;
    }

    private void ShowApplicationUpdateError(string message)
    {
        if (_applicationUpdateClosed || IsDisposed || Disposing)
            return;

        MessageBox.Show(
            this,
            message,
            _text["appUpdate.errorTitle"],
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }

    private bool IsCurrentApplicationUpdateCheck(CancellationTokenSource request) =>
        ReferenceEquals(_applicationUpdateCheckCancellation, request) &&
        !request.IsCancellationRequested &&
        !_applicationUpdateClosed &&
        !_closePending &&
        !IsDisposed &&
        !Disposing;

    private bool CanBeginApplicationUpdateAction() =>
        !_busy &&
        !_writing &&
        !_closePending &&
        !_applicationUpdateClosed &&
        !IsDisposed &&
        !Disposing;

    private void CancelApplicationUpdateWork()
    {
        if (_applicationUpdateClosed)
            return;

        _applicationUpdateClosed = true;
        _applicationUpdateCheckCancellation?.Cancel();
        _applicationUpdateLifetime.Cancel();
    }

    private static string DisplayUpdateVersion(Version version) =>
        version.ToString(3);

    private string FormatApplicationUpdateNotes(UpdateRelease release)
    {
        string releaseUrl = string.Format(
            _text["appUpdate.fullNotes"],
            release.ReleaseUrl.AbsoluteUri);
        if (string.IsNullOrWhiteSpace(release.Notes))
            return _text["appUpdate.noNotes"] + Environment.NewLine + releaseUrl;

        const int maximumCharacters = 1200;
        const int maximumExcerptLines = 13;
        string normalized = release.Notes
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        string[] lines = normalized.Split('\n');
        if (normalized.Length <= maximumCharacters && lines.Length <= 15)
            return normalized;

        string excerpt = string.Join(
            Environment.NewLine,
            lines.Take(maximumExcerptLines)).TrimEnd();
        int maximumExcerptLength = Math.Max(
            0,
            maximumCharacters - releaseUrl.Length -
                (Environment.NewLine.Length * 2) - 1);
        if (excerpt.Length > maximumExcerptLength)
        {
            int length = maximumExcerptLength;
            if (length > 0 && char.IsHighSurrogate(excerpt[length - 1]))
                length--;
            excerpt = excerpt[..length].TrimEnd();
        }
        return excerpt + "…" + Environment.NewLine + Environment.NewLine +
            releaseUrl;
    }
}
