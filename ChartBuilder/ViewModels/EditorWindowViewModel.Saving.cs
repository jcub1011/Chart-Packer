using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChartBuilder.Resources;
using ChartShared.Audio.Encoding;
using ChartShared.Core.Charting;
using ChartShared.Core.Charting.Commands;
using ChartShared.Core.Charting.Saving;
using ChartShared.Core.Charts;
using ChartShared.Core.Jobs;
using ChartShared.Core.Launching;
using ChartShared.Core.Metadata;
using ChartShared.Core.Packing;
using ChartShared.Core.Scanning;
using ChartShared.Core.Settings;
using ChartShared.Core.Validation;
using ChartShared.UI.Services;
using ChartShared.Video;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace ChartBuilder.ViewModels
{
    /// <summary>The Editor window's saving: Save, a new chart's first save, Pack, Export copy, and closing.</summary>
    /// <remarks>
    /// A save takes its snapshot of the chart on the UI thread, then writes and checks it and saves it off it, so editing
    /// goes on meanwhile; the chart counts as saved as it was at the snapshot (charter-spec C17 item 1, §4.6).
    /// </remarks>
    public sealed partial class EditorWindowViewModel
    {
        private static ILogger Logger => Log.ForContext<EditorWindowViewModel>();

        // How long a save waits for the stems to be read, to place the song events, before going with what was last heard.
        private static readonly TimeSpan AudibleWaitLimit = TimeSpan.FromSeconds(30);

        /// <summary>Whether a save, a pack or an export is running.</summary>
        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(PackCommand), nameof(ExportCopyCommand), nameof(NewChartCommand), nameof(OpenChartCommand), nameof(OpenRecentCommand))]
        public partial bool IsSaving { get; private set; }

        /// <summary>
        /// Whether the chart, or the song around it, has edits that aren't saved: closing asks first. A chart recovered from
        /// an autosave has, until it's saved.
        /// </summary>
        public bool HasUnsavedChanges => (_undo.IsDirty || Song.HasUserChanges) && !_discarded;

        // Whether the user chose to close without saving, so the edits no longer count as unsaved.
        private bool _discarded;

        /// <summary>What Pack does, or why it can't run, for its tooltip.</summary>
        public string PackToolTip => Song.Entry is { Kind: SongEntryKind.SngFile } ? Strings.PackSngToolTip
            : Findings.ErrorCount > 0 ? string.Format(CultureInfo.CurrentCulture, Strings.PackErrorsToolTipFormat, Findings.ErrorCount)
            : Strings.PackToolTip;

        /// <summary>Why Export copy can't run, for its tooltip.</summary>
        public string ExportCopyToolTip => Song.IsNew ? Strings.ExportCopyNewChartToolTip : Strings.ExportCopyToolTip;

        /// <summary>
        /// Asks Save, Discard or Cancel when the chart has unsaved edits (charter-spec C15 item 7), and saves if asked to.
        /// </summary>
        /// <returns>Whether the window can close: nothing unsaved, Discard, or a save that went through.</returns>
        public async Task<bool> ConfirmCloseAsync()
        {
            if (IsSaving)
                return false;
            if (!HasUnsavedChanges)
                return true;

            var choice = await _confirmations.ChooseAsync(
                Strings.CloseUnsavedTitle,
                string.Format(CultureInfo.CurrentCulture, Strings.CloseUnsavedMessageFormat, Song.Title ?? Strings.EditorUntitledChart),
                Strings.SaveButton,
                Strings.DiscardButton,
                "SaveStroke",
                "TrashStroke");
            switch (choice)
            {
                case ConfirmChoice.First:
                    // Edits made while the save ran aren't in it, so the window stays open to be asked about them.
                    return await SaveCoreAsync() && !HasUnsavedChanges;
                case ConfirmChoice.Second:
                    // The edits are discarded, so their autosave goes with them, once any being written is done.
                    await WaitForAutosaveAsync();
                    DeleteRecovery();
                    _discarded = true;
                    return true;
                default:
                    return false;
            }
        }

        [RelayCommand(CanExecute = nameof(CanSave))]
        private Task SaveAsync() => SaveCoreAsync();

        private bool CanSave() => !IsSaving;

        [RelayCommand(CanExecute = nameof(CanPack))]
        private async Task PackAsync()
        {
            // A new chart has no folder to name the .sng from until it's first saved.
            if (Song.IsNew && !await SaveCoreAsync())
                return;
            if (Song.Entry is not { } entry)
                return;

            // An Error is something the games read differently from what's written, so it stops packing (charter-spec C16
            // item 4); the findings are brought up to date before the export dialog opens.
            await Findings.SettleAsync();
            if (Findings.ErrorCount > 0)
            {
                Messages.Error(string.Format(CultureInfo.CurrentCulture, Strings.PackErrorsFormat, Findings.ErrorCount));
                return;
            }

            // The export dialog previews what will be packed and asks where it goes: nothing is
            // written until Export is chosen there. The pack folder is only its default location.
            var dialog = BuildExportDialog(entry);
            if (!await _services.ExportSng.AskAsync(dialog))
                return;

            var remembered = _settings.Settings;
            remembered.LastExportFolder = dialog.ExportFolder;
            remembered.LastExportPolicy = dialog.Policy;
            remembered.LastAudioProcessing = dialog.AudioProcessing;
            remembered.LastTranscodeBitrateKbps = dialog.TranscodeBitrateKbps;
            remembered.LastStripVideoAudio = dialog.StripAudioFromVideo;
            _settings.Save();

            // The song itself isn't saved: what's packed is a copy of it with its unsaved changes, made in a temp folder.
            // Editing stops while IsSaving, so what's checked below is what's copied.
            Editor.Session.Tools.Cancel();
            IsSaving = true;
            string? staging = null;
            try
            {
                // Edits made while the dialog was open may have brought in Errors.
                await Findings.SettleAsync();
                if (Findings.ErrorCount > 0)
                {
                    Messages.Error(string.Format(CultureInfo.CurrentCulture, Strings.PackErrorsFormat, Findings.ErrorCount));
                    return;
                }

                var temp = Directory.CreateTempSubdirectory("chartbuilder-pack-");
                staging = temp.FullName;

                // The copy sits where the song does under the pack's scan root, so the layout puts the .sng where the dialog said.
                var (scanRoot, _, layout) = ChartPackerSettingsFile.PackSettings(_services.ChartPackerSettingsFile).PackOf(entry);
                bool isSng = entry.Kind == SongEntryKind.SngFile;
                string name = isSng ? Path.GetFileNameWithoutExtension(entry.FullPath) : Path.GetFileName(Path.TrimEndingDirectorySeparator(entry.FullPath));
                if (name.Length == 0)
                    name = "song";
                string relativeParent = "";
                if (!isSng && layout == OutputLayout.Mirror)
                {
                    string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scanRoot));
                    string item = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.FullPath));
                    if (!OutputPaths.PathComparer.Equals(item, root))
                        relativeParent = Path.GetDirectoryName(Path.GetRelativePath(root, item)) ?? "";

                    // A song outside the scan root has no place under it: the copy goes at the top of the staging folder
                    // rather than out of it, or, rooted, over the song itself.
                    if (Path.IsPathRooted(relativeParent) || relativeParent == ".." || relativeParent.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        relativeParent = "";
                }

                string copy = Path.Combine(staging, relativeParent, name);
                var result = await WriteCopyAsync(entry, copy);
                if (result is null)
                    return;
                if (!result.Extracted)
                {
                    Messages.Error(string.Format(CultureInfo.CurrentCulture, Strings.ExportFailedFormat, FirstError(result.Findings) ?? ""));
                    return;
                }

                var copyEntry = SongOpener.EntryOf(copy);
                if (copyEntry is null)
                {
                    Messages.Error(Strings.PackCopyUnreadable);
                    return;
                }

                if (dialog.StripAudioFromVideo)
                    await StripVideoAudioAsync(copy, _closing.Token);

                await PackToSngAsync(copyEntry, staging, isSng ? OutputLayout.Flat : layout, dialog);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Messages.Error(string.Format(CultureInfo.CurrentCulture, Strings.PackFailedFormat, ex.Message));
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (staging is not null)
                    StagingPath.TryDeleteDirectory(staging);
                IsSaving = false;
            }
        }

        private bool CanPack() => !IsSaving && Findings.ErrorCount == 0;

        /// <summary>The export dialog for <paramref name="entry"/>, pre-filled with the last choices and the song as Export leaves it.</summary>
        private ExportSngViewModel BuildExportDialog(SongEntry entry)
        {
            bool isSng = entry.Kind == SongEntryKind.SngFile;
            var packSettings = ChartPackerSettingsFile.PackSettings(_services.ChartPackerSettingsFile);
            string songPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.FullPath));
            string songParent = Path.GetDirectoryName(songPath) ?? songPath;

            string initialFolder = _settings.Settings.LastExportFolder
                ?? _settings.Settings.DefaultPackFolder
                ?? packSettings.OutputFolder
                ?? songParent;
            if (string.IsNullOrWhiteSpace(initialFolder))
                initialFolder = songParent;

            Func<string, string> targetFor;
            if (isSng)
            {
                string fileName = Path.GetFileName(entry.FullPath);
                targetFor = dest => Path.Combine(dest, fileName);
            }
            else
            {
                var (scanRoot, _, layout) = packSettings.PackOf(entry);
                targetFor = dest => OutputPaths.PackTarget(entry, scanRoot, dest, layout);
            }

            var metadata = Song.EffectivePairs()
                .Select(p => new ExportMetadataRow(p.Key, p.Value))
                .ToList();
            string artStatus = Song.EffectiveMedia(MediaSlot.AlbumArt) switch
            {
                MediaRef.SourceRef source => Path.GetFileName(source.Path),
                MediaRef.StoredRef => Song.StoredFilesOf(MediaSlot.AlbumArt).FirstOrDefault() ?? Strings.ExportSngArtNone,
                _ => Strings.ExportSngArtNone,
            };
            var stems = Song.Tracks
                .Select(t =>
                {
                    string fileName = t.IsStaged && t.StagedSourcePath is { } staged ? Path.GetFileName(staged) : t.StoredName;
                    return new ExportStemRow(t.Stem, fileName, Path.GetExtension(fileName).Equals(".opus", StringComparison.OrdinalIgnoreCase));
                })
                .OrderBy(t => AudioStems.OrderOf(t.Stem))
                .ToList();
            bool hasVideo = Song.EffectiveMedia(MediaSlot.BackgroundVideo) is not MediaRef.NoneRef;

            return new ExportSngViewModel(
                Song.Title ?? entry.DisplayName,
                metadata,
                artStatus,
                Art.AlbumArt.Image,
                stems,
                initialFolder,
                isSng,
                Findings.ErrorCount,
                Song.PendingChanges().Count + Song.Media.Count + (_undo.IsDirty ? 1 : 0),
                _settings.Settings.LastExportPolicy ?? packSettings.Policy,
                _settings.Settings.LastAudioProcessing,
                targetFor,
                _services.FolderPicker,
                Strings.PackPickerTitle,
                transcodeAvailable: OpusTranscoder.IsAvailable,
                initialBitrateKbps: _settings.Settings.LastTranscodeBitrateKbps,
                hasVideo: hasVideo,
                initialStripAudio: _settings.Settings.LastStripVideoAudio);
        }

        /// <summary>Rewrites the staged copy's background videos without their audio, when they have any.</summary>
        private async Task StripVideoAudioAsync(string songFolder, CancellationToken cancellationToken)
        {
            var videos = Directory.EnumerateFiles(songFolder, "*", SearchOption.TopDirectoryOnly)
                .Where(path => SongBackgrounds.IsName(Path.GetFileName(path), BackgroundKind.Video))
                .ToList();
            if (videos.Count == 0)
                return;

            if (!VideoAudioStripper.IsAvailable)
            {
                Messages.Warning(Strings.ExportSngStripAudioUnavailable);
                return;
            }

            foreach (string video in videos)
            {
                try
                {
                    await Task.Run(() => VideoAudioStripper.StripInPlace(video, cancellationToken), cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or NotSupportedException)
                {
                    Messages.Warning(string.Format(CultureInfo.CurrentCulture, Strings.ExportSngStripAudioFailedFormat, ex.Message));
                }
            }
        }

        /// <summary>Packs a song folder to the dialog's location with its if-exists choice, transcoding first when asked, behind a progress dialog.</summary>
        private async Task PackToSngAsync(SongEntry entry, string scanRoot, OutputLayout layout, ExportSngViewModel dialog)
        {
            var options = new PackOptions(
                TranscodeToOpus: dialog.TranscodeToOpus,
                OpusBitrateKbps: dialog.TranscodeBitrateKbps,
                CombineStems: dialog.CombineStems);
            IPackTranscoder? transcoder = dialog.ProcessesAudio ? new OpusPackTranscoder() : null;

            // The .sng is held while it's written, so a song open elsewhere isn't written over (charter-spec §4.8).
            var locks = new SongLockSet(SongLockHolder.ChartBuilder);
            JobItemResult? result = null;
            bool finished;
            if (_services.ExportProgress is { } progressService)
            {
                var progress = new ExportProgressViewModel();
                finished = await progressService.RunAsync(
                    progress,
                    (exportProgress, ct) => SongJob.RunAsync(
                        JobKind.Pack, [entry], scanRoot, dialog.ExportFolder, dialog.Policy,
                        new Reporter(r => result = r), layout, options, transcoder, exportProgress, locks, ct));
            }
            else
            {
                await SongJob.RunAsync(
                    JobKind.Pack, [entry], scanRoot, dialog.ExportFolder, dialog.Policy,
                    new Reporter(r => result = r), layout, options, transcoder, exportProgress: null, locks);
                finished = true;
            }

            if (!finished)
            {
                Messages.Post(Severity.Warning, Strings.ExportProgressCancelled);
                return;
            }

            var (severity, message) = PackNotice(result);
            Messages.Post(severity, message);
        }

        [RelayCommand(CanExecute = nameof(CanExportCopy))]
        private async Task ExportCopyAsync()
        {
            if (Song.Entry is not { } entry)
                return;
            string? parent = await _services.FolderPicker.PickFolderAsync(Strings.ExportCopyPickerTitle);
            if (parent is null)
                return;

            string name = entry.Kind == SongEntryKind.SngFile ? Path.GetFileNameWithoutExtension(entry.FullPath) : Path.GetFileName(entry.FullPath);
            string target = Path.Combine(parent, name);
            IsSaving = true;
            try
            {
                var result = await WriteCopyAsync(entry, target);
                if (result is null)
                    return;
                if (result.Extracted)
                    Messages.Info(string.Format(CultureInfo.CurrentCulture, Strings.ExportedFormat, target));
                else
                    Messages.Error(string.Format(CultureInfo.CurrentCulture, Strings.ExportFailedFormat, FirstError(result.Findings) ?? ""));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Messages.Error(string.Format(CultureInfo.CurrentCulture, Strings.ExportFailedFormat, ex.Message));
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                IsSaving = false;
            }
        }

        /// <summary>
        /// Writes a copy of <paramref name="entry"/> as the song folder <paramref name="target"/>, as a save would write it, with
        /// the song events placed and the unsaved changes applied; the song itself is left as it is.
        /// </summary>
        /// <returns>The result of the copy, or <see langword="null"/> when the chart didn't read back as written, which is on the message bar.</returns>
        private async Task<UnpackResult?> WriteCopyAsync(SongEntry entry, string target)
        {
            var snapshot = await SnapshotToWriteAsync();
            var request = ChartSaver.RequestFor(Song, snapshot, Song.PendingChanges(), Song.IsImport ? Song.Opened!.ChartName : null);
            var written = await Task.Run(() => ChartSaver.Check(request));
            if (!written.IsValid)
            {
                Messages.Error(ReadBackFailedNotice(written));
                return null;
            }

            return await Task.Run(() => ChartSaver.ExportAsync(entry, request, written, target));
        }

        private bool CanExportCopy() => !IsSaving && !Song.IsNew;

        /// <summary>
        /// Saves the chart and its pending <c>song.ini</c> changes (charter-spec C17 item 1): to the song through its draft,
        /// or for a new chart, as its song folder, asking where first.
        /// </summary>
        /// <returns>Whether it was saved; why not is on the message bar, or the user cancelled.</returns>
        private async Task<bool> SaveCoreAsync()
        {
            if (IsSaving)
                return false;

            // A gesture's preview is taken back, so it's never saved.
            Editor.Session.Tools.Cancel();
            if (Song.IsNew)
                return await FirstSaveAsync();

            var changes = Song.PendingChanges();
            string? removeChart = null;
            if (Song.IsImport)
            {
                // A .chart's first save replaces it with a notes.mid, so the games don't pick between two charts (C2 item 3).
                var choice = await _confirmations.ChooseAsync(
                    Strings.SaveImportTitle,
                    string.Format(CultureInfo.CurrentCulture, Strings.SaveImportMessageFormat, Song.Opened!.ChartName, ChangesText(changes, Song.Media)),
                    Strings.SaveImportRemoveButton,
                    Strings.SaveImportKeepButton);
                if (choice == ConfirmChoice.Cancel)
                    return false;
                if (choice == ConfirmChoice.First)
                    removeChart = Song.Opened.ChartName;
            }
            else if ((changes.Count > 0 || Song.Media.Count > 0) && !await _confirmations.ConfirmAsync(
                         Strings.SaveConfirmTitle,
                         string.Format(CultureInfo.CurrentCulture, Strings.SaveConfirmMessageFormat, ChangesText(changes, Song.Media)),
                         Strings.SaveButton))
            {
                return false;
            }

            var entry = Song.Entry!;
            var released = ReleasedFiles.None;
            IsSaving = true;
            try
            {
                var snapshot = await SnapshotToWriteAsync();
                var point = _undo.Mark();
                int version = _version;
                var request = ChartSaver.RequestFor(Song, snapshot, changes, removeChart);
                var slots = request.Media?.Keys.ToList() ?? [];

                // An autosave already being written finishes first, so it can't land on the save's recovery file.
                await WaitForAutosaveAsync();
                var written = await Task.Run(() => ChartSaver.Check(request));
                if (!written.IsValid)
                {
                    Messages.Error(ReadBackFailedNotice(written));
                    return false;
                }

                await WriteRecoveryForSaveAsync(written.Bytes, version);

                // The files the save replaces or removes are kept first, so undo can still bring them back, and the editor
                // lets go of the ones it has open, which couldn't be replaced while it held them. A .sng's readers share
                // the delete, so a .sng save leaves its audio and video playing.
                var stash = _stash ??= MediaStash.Create();
                var kept = await Task.Run(() => stash.KeepAsync(Song, slots));
                released = ReleaseFilesFor(slots);
                var findings = await Task.Run(() => ChartSaver.SaveAsync(entry, request, written));
                if (FirstError(findings) is { } error)
                {
                    Messages.Error(string.Format(CultureInfo.CurrentCulture, Strings.SaveFailedFormat, error));
                    return false;
                }

                _undo.MarkSaved(point);
                Song.SongEventsSaved(request.Snapshot);
                Song.Saved(ChartSaver.SavedSong(Song, entry, request), PartsOf(request.Snapshot), new MediaSaveResult(slots, kept));
                AfterSaved(null);
                Messages.Info(Strings.SavedStatus);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Logger.Error(ex, "Saving {Song} failed", entry.FullPath);
                Messages.Error(string.Format(CultureInfo.CurrentCulture, Strings.SaveFailedFormat, ex.Message));
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                IsSaving = false;
                if (released != ReleasedFiles.None)
                    ReopenFiles(released);
            }
        }

        /// <summary>What a save let go of, so only that is opened again once it's done.</summary>
        [Flags]
        private enum ReleasedFiles
        {
            None = 0,
            Tracks = 1,
            Video = 2,
        }

        /// <summary>
        /// Lets go of the song's files the save replaces or removes, which are held open while
        /// they're played and drawn: the audio, when a track changes, and the background video, when it does.
        /// </summary>
        /// <returns>What was let go of, to be opened again once the save is done.</returns>
        private ReleasedFiles ReleaseFilesFor(IReadOnlyCollection<MediaSlot> slots)
        {
            var released = ReleasedFiles.None;
            if (slots.Any(s => s.Kind == MediaKind.Track))
            {
                _tracksTimer.Stop();
                Playback.Release();
                Audio.Release();
                released |= ReleasedFiles.Tracks;
            }

            if (slots.Contains(MediaSlot.BackgroundVideo))
            {
                Art.Release();
                released |= ReleasedFiles.Video;
            }

            return released;
        }

        /// <summary>Opens what <see cref="ReleaseFilesFor"/> let go of again, as the song is now: saved, or as it was.</summary>
        private void ReopenFiles(ReleasedFiles released)
        {
            // Only what was let go of: a video's save doesn't tear down and rebuild the audio and its waveforms.
            if ((released & ReleasedFiles.Tracks) != 0)
                _ = ReloadAudioAsync();
            if ((released & ReleasedFiles.Video) != 0)
                Art.Refresh();
        }

        /// <summary>
        /// A new chart's first save (charter-spec C1): asks for its name and artist if either isn't set, then where its
        /// song folder goes, makes the folder, then locks the song, puts it on the recent songs and goes on with it as a
        /// song opened from there. The name and artist are put in the chart only once the folder is chosen, so cancelling
        /// leaves the chart as it was.
        /// </summary>
        private async Task<bool> FirstSaveAsync()
        {
            var pairs = Song.EffectivePairs();
            string Value(string key) => pairs.LastOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value?.Trim() ?? "";
            string name = Value("name");
            string artist = Value("artist");
            bool asked = false;
            if (name.Length == 0 || artist.Length == 0)
            {
                // Whichever is set starts filled in; both are needed for the folder's name.
                var info = new SongInfoViewModel(name, artist);
                if (!await _services.FirstSave.AskSongInfoAsync(info))
                    return false;

                name = info.Name.Trim();
                artist = info.Artist.Trim();
                asked = true;
            }

            var dialog = new FirstSaveViewModel(
                _services.FolderPicker,
                name,
                artist,
                _settings.Settings.LastNewChartFolder ?? ChartPackerSettingsFile.LibraryRoot(_services.ChartPackerSettingsFile));
            if (!await _services.FirstSave.AskAsync(dialog))
                return false;

            var target = dialog.Target;
            SongLock? songLock;
            try
            {
                songLock = SongLock.TryAcquire(target.FullPath, SongLockHolder.ChartBuilder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Messages.Error(string.Format(CultureInfo.CurrentCulture, Strings.SaveFailedFormat, ex.Message));
                return false;
            }

            if (songLock is null)
            {
                await _confirmations.AlertAsync(
                    Strings.SongLockedTitle,
                    LockedText(target.FullPath, Strings.FirstSaveLockedFormat, Strings.FirstSaveLockedInPackerFormat, Strings.FirstSaveLockedElsewhereFormat));
                return false;
            }

            if (asked && SongCommands.SetValues(Song, new Dictionary<string, string?> { ["name"] = name, ["artist"] = artist }) is { } set
                && !TryApplyChartSettings(set))
            {
                // Refused, so the song folder would be named for values the chart doesn't have.
                songLock.Dispose();
                return false;
            }

            string keyBefore = RecoveryKey;
            var stems = Song.Tracks.Select(t => new NewChartStem(t.StagedSourcePath!, t.Stem)).ToList();
            IsSaving = true;
            try
            {
                var snapshot = await SnapshotToWriteAsync();
                var point = _undo.Mark();
                var request = ChartSaver.RequestFor(Song, snapshot, Song.PendingChanges());
                await WaitForAutosaveAsync();
                var written = await Task.Run(() => ChartSaver.Check(request));
                if (!written.IsValid)
                {
                    Messages.Error(ReadBackFailedNotice(written));
                    return false;
                }

                // Nothing of the song's own is replaced, so nothing need be kept; the tracks are read from where they are.
                string folder = await Task.Run(() => ChartSaver.SaveNewAsync(target, request, written, stems));
                var entry = SongOpener.EntryOf(folder)!;
                _songLock?.Dispose();
                _songLock = songLock;
                songLock = null;

                _undo.MarkSaved(point);
                Song.SongEventsSaved(request.Snapshot);
                Song.Saved(ChartSaver.SavedSong(Song, entry, request), PartsOf(request.Snapshot));
                AfterSaved(keyBefore);
                var settings = _settings.Settings;
                settings.LastNewChartFolder = target.ParentFolder;
                settings.RecentSongs = RecentSongs.Add(settings.RecentSongs, new RecentSong { Path = entry.FullPath, Title = Song.Title ?? "", OpenedAt = DateTimeOffset.Now });
                _settings.Save();
                RefreshRecent();
                _services.JumpList.Refresh();
                Messages.Info(string.Format(CultureInfo.CurrentCulture, Strings.FirstSavedStatusFormat, folder));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Logger.Error(ex, "Saving the new chart to {Folder} failed", target.FullPath);
                Messages.Error(string.Format(CultureInfo.CurrentCulture, Strings.SaveFailedFormat, ex.Message));
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                // Still held only if the save didn't go through.
                songLock?.Dispose();
                IsSaving = false;
            }
        }

        private static HashSet<ChartInstrument> PartsOf(EditableChart chart) => [.. chart.Parts.Select(p => p.Instrument)];

        /// <summary>
        /// The chart to write: a copy of the one open with <c>[music_start]</c>, <c>[music_end]</c> and <c>[end]</c> placed
        /// (charter-spec C8 item 5), once the stems are read to say where the music is heard. A track change still waiting
        /// is taken up first. A gesture started meanwhile is taken back, so it's never saved.
        /// </summary>
        /// <exception cref="OperationCanceledException">The editor closed while the stems were read.</exception>
        private async Task<EditableChart> SnapshotToWriteAsync()
        {
            if (_tracksTimer.IsEnabled)
                await ReloadAudioAsync();

            AudibleRange? audible;
            var settled = Audio.AudibleSettledAsync(_closing.Token);
            if (!settled.IsCompleted)
                Messages.Info(Strings.SaveMeasuringAudio);
            try
            {
                audible = await settled.WaitAsync(AudibleWaitLimit, _closing.Token);
            }
            catch (TimeoutException)
            {
                // A stem that's still being read after this long goes with what was last heard.
                audible = Editor.Session.Audible;
            }

            Editor.Session.Tools.Cancel();
            return SongEventPlacement.WithSongEvents(Song.Chart, Editor.Session.SongEventsWith(audible));
        }

        // Nothing of the song's own can be edited, undone or redone while a save runs, as the save moves the song on to
        // what it wrote.
        partial void OnIsSavingChanged(bool value)
        {
            ChartSettings.IsSaving = value;
            Metadata.IsSaving = value;
            Tracks.IsSaving = value;
            Art.IsSaving = value;
            UndoCommand.NotifyCanExecuteChanged();
            RedoCommand.NotifyCanExecuteChanged();
        }

        /// <summary>Refreshes what follows whether the chart is saved: the title's mark.</summary>
        private void RefreshSaveState()
        {
            Title = TitleOf();
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(PackToolTip));
            OnPropertyChanged(nameof(ExportCopyToolTip));
            OnPropertyChanged(nameof(ShowSongToolTip));
            PackCommand.NotifyCanExecuteChanged();
            ExportCopyCommand.NotifyCanExecuteChanged();
            ShowSongCommand.NotifyCanExecuteChanged();
        }

        // The save's song.ini changes, then its changes to the art, backgrounds and tracks, a line each.
        private static string ChangesText(IReadOnlyList<PendingSongIniChange> changes, IReadOnlyDictionary<MediaSlot, MediaChange> media)
        {
            var lines = changes.Select(c => c.Value is { } value
                ? string.Format(CultureInfo.CurrentCulture, Strings.PendingChangeFormat, c.Key, value)
                : string.Format(CultureInfo.CurrentCulture, Strings.PendingChangeRemovedFormat, c.Key)).ToList();
            foreach (var (slot, change) in media.OrderBy(m => m.Key.Kind).ThenBy(m => AudioStems.OrderOf(m.Key.Stem ?? "")))
            {
                string what = MediaName(slot);
                lines.Add(change.SourcePath is { } source
                    ? string.Format(CultureInfo.CurrentCulture, Strings.PendingFileFormat, what, Path.GetFileName(source))
                    : string.Format(CultureInfo.CurrentCulture, Strings.PendingFileRemovedFormat, what));
            }

            return lines.Count == 0 ? Strings.PendingChangesNone : string.Join(Environment.NewLine, lines);
        }

        /// <summary>A slot as the save's confirmation names it: "album art", "background video", or a track's stem.</summary>
        private static string MediaName(MediaSlot slot) => slot.Kind switch
        {
            MediaKind.AlbumArt => Strings.PendingAlbumArtName,
            MediaKind.BackgroundImage => Strings.PendingBackgroundImageName,
            MediaKind.BackgroundVideo => Strings.PendingBackgroundVideoName,
            _ => string.Format(CultureInfo.CurrentCulture, Strings.PendingTrackNameFormat, slot.Stem),
        };

        /// <summary>That the chart didn't read back as it was written, and where (charter-spec §4.3), so it wasn't saved.</summary>
        private static string ReadBackFailedNotice(ChartWriteResult written)
        {
            var places = written.GameDifferences
                .Select(d => d.Times.Count > 0 ? $"{d.Kind} ({string.Join(", ", d.Times.Take(3).Select(FormatTime))})" : d.Kind.ToString())
                .Concat(written.ModelDifferences.Take(3).Select(d => d.Description))
                .Concat(written.ReloadIssues.Take(3).Select(i => i.ToString()))
                .Take(5);
            Logger.Error("A save was stopped by its read-back check: {Places}", string.Join("; ", places));
            return string.Format(CultureInfo.CurrentCulture, Strings.SaveReadBackFailedFormat, string.Join("; ", places));
        }

        private static string FormatTime(TimeSpan time) => time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss\.fff" : @"m\:ss\.fff", CultureInfo.CurrentCulture);

        private static string? FirstError(IEnumerable<Finding> findings) => findings.FirstOrDefault(f => f.Severity == Severity.Error)?.Message;

        private static (Severity Severity, string Message) PackNotice(JobItemResult? result) => result switch
        {
            null => (Severity.Warning, Strings.PackNoResult),
            { Status: JobItemStatus.Succeeded or JobItemStatus.SucceededWithWarnings } => (Severity.Info, string.Format(CultureInfo.CurrentCulture, Strings.PackedFormat, result.OutputPath)),
            { Status: JobItemStatus.Skipped, SkipReason: SkipReason.OutputExists } => (Severity.Warning, string.Format(CultureInfo.CurrentCulture, Strings.PackSkippedExistsFormat, result.OutputPath)),
            { Status: JobItemStatus.Skipped, SkipReason: SkipReason.OutputInUse } => (Severity.Warning, string.Format(CultureInfo.CurrentCulture, Strings.PackSkippedInUseFormat, result.OutputPath)),
            _ => (Severity.Error, string.Format(CultureInfo.CurrentCulture, Strings.PackFailedFormat, result.ErrorMessage ?? FirstError(result.Findings) ?? result.Status.ToString())),
        };

        /// <summary>Takes a job's results as they come, on the job's thread.</summary>
        private sealed class Reporter(Action<JobItemResult> report) : IProgress<JobItemResult>
        {
            public void Report(JobItemResult value) => report(value);
        }
    }
}
