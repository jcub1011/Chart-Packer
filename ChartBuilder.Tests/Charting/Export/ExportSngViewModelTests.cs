using System.Globalization;
using ChartBuilder.Resources;
using ChartBuilder.ViewModels;
using ChartShared.Audio.Encoding;
using ChartShared.Core.Jobs;
using ChartShared.Core.Packing;
using ChartShared.UI.Services;

namespace ChartBuilder.Tests.Charting.Export;

/// <summary>The Export to .sng dialog's logic: target preview, if-exists choice, error and transcode gates.</summary>
[TestClass]
public sealed class ExportSngViewModelTests
{
    private sealed class StubFolders(string? pick) : IFolderPickerService
    {
        public Task<string?> PickFolderAsync(string title, string? startFolder = null) => Task.FromResult(pick);
    }

    private static ExportSngViewModel Dialog(
        string folder = "/out",
        OverwritePolicy policy = OverwritePolicy.Overwrite,
        AudioProcessing processing = AudioProcessing.None,
        bool isSng = false,
        int errors = 0,
        int pending = 0,
        Func<string, string>? targetFor = null,
        Func<string, bool>? exists = null,
        IReadOnlyList<ExportStemRow>? stems = null,
        bool transcodeAvailable = true,
        int bitrateKbps = 128,
        bool hasVideo = false,
        bool stripAudio = true) => new(
        "Artist – Name",
        [new ExportMetadataRow("name", "Name")],
        "album.png",
        null,
        stems ?? [new ExportStemRow("guitar", "guitar.ogg", false), new ExportStemRow("song", "song.opus", true)],
        folder,
        isSng,
        errors,
        pending,
        policy,
        processing,
        targetFor ?? (dest => dest + "/Band.sng"),
        new StubFolders(null),
        "Browse",
        exists ?? (_ => false),
        transcodeAvailable,
        bitrateKbps,
        hasVideo,
        stripAudio);

    private static void Choose(ExportSngViewModel vm, AudioProcessing processing) =>
        vm.SelectedAudio = vm.AudioChoices.First(c => c.Value == processing);

    [TestMethod]
    public void ShowsResolvedTargetAndAllowsExport()
    {
        var vm = Dialog();

        Assert.AreEqual("/out/Band.sng", vm.TargetPath);
        Assert.AreEqual("/out/Band.sng", vm.EffectiveTarget);
        Assert.IsTrue(vm.HasTarget);
        Assert.IsFalse(vm.TargetExists);
        Assert.IsNull(vm.Problem);
        Assert.IsTrue(vm.ExportCommand.CanExecute(null));
    }

    [TestMethod]
    public void EmptyFolderBlocksExport()
    {
        var vm = Dialog(folder: "");

        Assert.AreEqual("", vm.TargetPath);
        Assert.IsNotNull(vm.Problem);
        Assert.IsFalse(vm.ExportCommand.CanExecute(null));
    }

    [TestMethod]
    public void ExistingTargetWithOverwriteWarnsButAllows()
    {
        var vm = Dialog(exists: _ => true);

        Assert.IsTrue(vm.TargetExists);
        Assert.IsNotNull(vm.ExistsText);
        Assert.AreEqual("/out/Band.sng", vm.EffectiveTarget);
        Assert.IsNull(vm.Problem);
        Assert.IsTrue(vm.ExportCommand.CanExecute(null));
    }

    [TestMethod]
    public void RenameOffersFirstFreeName()
    {
        string folder = Path.Combine("out");
        var taken = new HashSet<string>(
            [Path.Combine(folder, "Band.sng"), Path.Combine(folder, "Band (2).sng")]);
        var vm = Dialog(
            folder: folder,
            policy: OverwritePolicy.Rename,
            targetFor: dest => Path.Combine(dest, "Band.sng"),
            exists: taken.Contains);

        Assert.AreEqual(Path.Combine(folder, "Band (3).sng"), vm.EffectiveTarget);
        Assert.IsNotNull(vm.RenameText);
        Assert.IsNull(vm.Problem);
    }

    [TestMethod]
    public void SkipKeepsPreferredTargetForCommitToDecide()
    {
        var vm = Dialog(policy: OverwritePolicy.Skip, exists: _ => true);

        Assert.AreEqual("/out/Band.sng", vm.EffectiveTarget);
        Assert.IsNull(vm.Problem);
    }

    [TestMethod]
    public void ErrorsBlockExport()
    {
        var vm = Dialog(errors: 2);

        Assert.AreEqual(Strings.ExportSngErrorsProblem, vm.Problem);
        Assert.IsNotNull(vm.ErrorsText);
        Assert.AreNotEqual(vm.ErrorsText, vm.Problem);
        Assert.IsFalse(vm.ExportCommand.CanExecute(null));
    }

    [TestMethod]
    public void TranscodeWithNonOpusAllowsExportWhenAvailable()
    {
        var vm = Dialog();

        Choose(vm, AudioProcessing.PackToOpus);

        Assert.IsFalse(vm.TranscodeBlocked);
        Assert.IsTrue(vm.ExportCommand.CanExecute(null));

        Choose(vm, AudioProcessing.None);

        Assert.IsFalse(vm.TranscodeBlocked);
        Assert.IsTrue(vm.ExportCommand.CanExecute(null));
    }

    [TestMethod]
    public void TranscodeUnavailableBlocksExportUntilUnchecked()
    {
        var vm = Dialog(transcodeAvailable: false);

        Choose(vm, AudioProcessing.PackToOpus);

        Assert.IsTrue(vm.TranscodeBlocked);
        Assert.IsFalse(vm.ExportCommand.CanExecute(null));

        Choose(vm, AudioProcessing.None);

        Assert.IsFalse(vm.TranscodeBlocked);
        Assert.IsTrue(vm.ExportCommand.CanExecute(null));
    }

    [TestMethod]
    public void QualityDefaultsToMusic128k()
    {
        var vm = Dialog();

        Assert.AreEqual(OpusQuality.Music, vm.SelectedQuality.Quality);
        Assert.AreEqual(128, vm.TranscodeBitrateKbps);
    }

    [TestMethod]
    public void QualityStartsNearestTheLastBitrate()
    {
        Assert.AreEqual(OpusQuality.High, Dialog(bitrateKbps: 192).SelectedQuality.Quality);
        Assert.AreEqual(OpusQuality.Voice, Dialog(bitrateKbps: 64).SelectedQuality.Quality);
        Assert.AreEqual(96, Dialog(bitrateKbps: 96).TranscodeBitrateKbps);
    }

    [TestMethod]
    public void TranscodeWithAllOpusStemsIsHarmless()
    {
        var vm = Dialog(stems: [new ExportStemRow("song", "song.opus", true)]);

        Choose(vm, AudioProcessing.PackToOpus);

        Assert.IsFalse(vm.TranscodeBlocked);
        Assert.IsTrue(vm.ExportCommand.CanExecute(null));
    }

    [TestMethod]
    public void SngSourceDisablesTranscode()
    {
        var vm = Dialog(isSng: true, processing: AudioProcessing.PackToOpus);

        Assert.IsFalse(vm.CanTranscode);
        Assert.IsFalse(vm.TranscodeToOpus);
        Assert.IsTrue(vm.ExportCommand.CanExecute(null));
    }

    [TestMethod]
    public void StemNotesFollowTranscodeToggle()
    {
        var vm = Dialog();

        Assert.Contains(s => s.Note == Strings.ExportSngStemAsIs, vm.StemDisplays);

        Choose(vm, AudioProcessing.PackToOpus);

        Assert.Contains(s => s.Note == Strings.ExportSngStemWillTranscode, vm.StemDisplays);
        Assert.IsTrue(vm.StemDisplays.Where(s => s.FileName == "song.opus").All(s => s.Note == Strings.ExportSngStemPassthrough));
    }

    [TestMethod]
    public void AudioProcessingDefaultsToWhatWasPassed()
    {
        Assert.AreEqual(AudioProcessing.None, Dialog().AudioProcessing);
        Assert.AreEqual(AudioProcessing.PackToOpus, Dialog(processing: AudioProcessing.PackToOpus).AudioProcessing);
        Assert.AreSequenceEqual(
            [AudioProcessing.None, AudioProcessing.PackToOpus, AudioProcessing.CombineStems],
            [.. Dialog().AudioChoices.Select(c => c.Value)]);
    }

    [TestMethod]
    public void SngSourceStaysOnNone()
    {
        var vm = Dialog(isSng: true, processing: AudioProcessing.CombineStems);

        Assert.AreEqual(AudioProcessing.None, vm.AudioProcessing);

        Choose(vm, AudioProcessing.CombineStems);

        Assert.AreEqual(AudioProcessing.None, vm.AudioProcessing);
    }

    [TestMethod]
    public void CombineNotesMixedStemsAndLeavesPreviewAndCrowdAlone()
    {
        var vm = Dialog(stems:
        [
            new ExportStemRow("guitar", "guitar.ogg", false),
            new ExportStemRow("drums", "drums.opus", true),
            new ExportStemRow("preview", "preview.ogg", false),
        ]);

        Choose(vm, AudioProcessing.CombineStems);

        Assert.IsTrue(vm.CombineStems);
        Assert.IsTrue(vm.ProcessesAudio);
        Assert.AreEqual(Strings.ExportSngStemWillCombine, vm.StemDisplays.Single(s => s.Stem == "guitar").Note);
        Assert.AreEqual(Strings.ExportSngStemWillCombine, vm.StemDisplays.Single(s => s.Stem == "drums").Note);
        Assert.AreEqual(Strings.ExportSngStemWillTranscode, vm.StemDisplays.Single(s => s.Stem == "preview").Note);
    }

    [TestMethod]
    public void CombineWithOneStemHasNothingToCombine()
    {
        var vm = Dialog(stems: [new ExportStemRow("guitar", "guitar.ogg", false)]);

        Choose(vm, AudioProcessing.CombineStems);

        Assert.AreEqual(Strings.ExportSngStemWillTranscode, vm.StemDisplays.Single().Note);
    }

    [TestMethod]
    public async Task BrowseTakesPickedFolder()
    {
        var vm = new ExportSngViewModel(
            "Artist – Name",
            [],
            "none",
            null,
            [],
            "/out",
            false,
            0,
            0,
            OverwritePolicy.Overwrite,
            AudioProcessing.None,
            dest => dest + "/Band.sng",
            new StubFolders("/picked"),
            "Browse");

        await vm.BrowseCommand.ExecuteAsync(null);

        Assert.AreEqual("/picked", vm.ExportFolder);
        Assert.AreEqual("/picked/Band.sng", vm.TargetPath);
    }

    [TestMethod]
    public void ExportRaisesExported()
    {
        var vm = Dialog();
        bool raised = false;
        vm.Exported += (_, _) => raised = true;

        vm.ExportCommand.Execute(null);

        Assert.IsTrue(raised);
    }

    [TestMethod]
    public void HeadlineFieldsGetDedicatedSpots()
    {
        var vm = new ExportSngViewModel(
            "Artist – Name",
            [
                new ExportMetadataRow("name", "Name"),
                new ExportMetadataRow("artist", "Artist"),
                new ExportMetadataRow("album", "Album"),
                new ExportMetadataRow("genre", "Rock"),
                new ExportMetadataRow("year", "2011"),
                new ExportMetadataRow("charter", "Charter"),
                new ExportMetadataRow("song_length", "204000"),
                new ExportMetadataRow("diff_guitar", "4"),
            ],
            "album.png",
            null,
            [],
            "/out",
            false,
            0,
            0,
            OverwritePolicy.Overwrite,
            AudioProcessing.None,
            dest => dest + "/Band.sng",
            new StubFolders(null),
            "Browse");

        Assert.AreEqual("Name", vm.Name);
        Assert.AreEqual("Artist", vm.Artist);
        Assert.AreEqual("Album", vm.Album);
        Assert.AreEqual("Rock", vm.Genre);
        Assert.AreEqual("2011", vm.Year);
        Assert.AreEqual("Charter", vm.Charter);
        Assert.AreEqual("3:24", vm.SongLength);
    }

    [TestMethod]
    public void MissingHeadlineFieldsAreHidden()
    {
        var vm = Dialog();

        Assert.AreEqual("Name", vm.Name);
        Assert.IsNull(vm.Album);
        Assert.IsNull(vm.SongLength);
        Assert.IsFalse(vm.HasAlbum);
        Assert.IsFalse(vm.HasSongLength);
    }

    [TestMethod]
    public void HeaderShowsTheExportedNameAndCharter()
    {
        var vm = Dialog();

        Assert.AreEqual("Name", vm.Headline);
        Assert.IsNull(vm.CharterText);
        Assert.IsTrue(vm.HasMetadata);
        Assert.AreEqual(string.Format(CultureInfo.CurrentCulture, Strings.ExportSngMetadataFormat, 1), vm.MetadataHeading);
    }

    [TestMethod]
    public void HeadlineFallsBackToTheSongTitleWithoutAName()
    {
        var vm = new ExportSngViewModel(
            "Artist – Title",
            [new ExportMetadataRow("charter", "Someone")],
            "album.png",
            null,
            [],
            "/out",
            false,
            0,
            0,
            OverwritePolicy.Overwrite,
            AudioProcessing.None,
            dest => dest + "/Band.sng",
            new StubFolders(null),
            "Browse");

        Assert.AreEqual("Artist – Title", vm.Headline);
        Assert.IsNotNull(vm.CharterText);
        Assert.Contains("Someone", vm.CharterText);
    }

    private static ExportSngViewModel WithTitle(string songTitle, params ExportMetadataRow[] metadata) => new(
        songTitle,
        metadata,
        "album.png",
        null,
        [],
        "/out",
        false,
        0,
        0,
        OverwritePolicy.Overwrite,
        AudioProcessing.None,
        dest => dest + "/Band.sng",
        new StubFolders(null),
        "Browse");

    [TestMethod]
    public void ArtistLineShownUnderTheName()
    {
        var vm = WithTitle("Band – Song", new ExportMetadataRow("name", "Song"), new ExportMetadataRow("artist", "Band"));

        Assert.AreEqual("Song", vm.Headline);
        Assert.AreEqual("Band", vm.ArtistLine);
    }

    [TestMethod]
    public void ArtistLineHiddenWhenTheFallbackTitleHasTheArtist()
    {
        var vm = WithTitle("Band – Song", new ExportMetadataRow("artist", "Band"));

        Assert.AreEqual("Band – Song", vm.Headline);
        Assert.IsNull(vm.ArtistLine);
    }

    [TestMethod]
    public void ArtistLineShownWhenTheFallbackTitleLacksTheArtist()
    {
        var vm = WithTitle("Some Folder", new ExportMetadataRow("artist", "Band"));

        Assert.AreEqual("Some Folder", vm.Headline);
        Assert.AreEqual("Band", vm.ArtistLine);
    }

    [TestMethod]
    public void BlockedTranscodeGivesTheShortProblem()
    {
        var vm = Dialog(transcodeAvailable: false);

        Choose(vm, AudioProcessing.PackToOpus);

        Assert.AreEqual(Strings.ExportSngTranscodeBlockedProblem, vm.Problem);
    }

    [TestMethod]
    public void StripAudioFromVideoStartsOnAndShowsOnlyWithAVideo()
    {
        var withVideo = Dialog(hasVideo: true);
        var withoutVideo = Dialog(hasVideo: false);

        Assert.IsTrue(withVideo.HasVideo);
        Assert.IsTrue(withVideo.StripAudioFromVideo);
        Assert.IsFalse(withoutVideo.HasVideo);
    }

    [TestMethod]
    public void StripAudioFromVideoRemembersTheLastChoice()
    {
        var vm = Dialog(hasVideo: true, stripAudio: false);

        Assert.IsFalse(vm.StripAudioFromVideo);
    }
}
