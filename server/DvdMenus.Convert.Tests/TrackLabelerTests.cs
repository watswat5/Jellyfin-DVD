using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Tests;

public class TrackLabelerTests
{
    internal static PlannedTrack Track(int id, string lang, bool keep = true, bool def = false, bool forced = false) =>
        new(id, 0, lang, $"{lang} {id:x}", keep, def, forced, null, null);

    internal static PlannedTitle Title(PlannedTrack[] audio, PlannedTrack[] subs, ContentType content = ContentType.Film,
        VideoStandard std = VideoStandard.Ntsc, bool wide = true, uint[]? palette = null) =>
        new(1, 1, [], "t", TitleMode.Compressed, content, [], [], audio, subs,
            new VideoAttributes(std, wide, 720, std == VideoStandard.Ntsc ? 480 : 576, false, false),
            palette ?? new uint[16], TimeSpan.FromMinutes(1));

    [Fact]
    public void LabelsKeptTracksInDiscOrder()
    {
        var t = Title(
            [Track(0x80, "eng"), Track(0x81, "fre", keep: false), Track(0x82, "spa", def: true), Track(0x83, "")],
            [Track(0x20, "eng", def: true), Track(0x21, "fre", keep: false), Track(0x22, "eng", forced: true)]);
        var l = TrackLabeler.Label(t);
        Assert.Equal(
        [
            new StreamLabel('a', 0, "eng", "eng 80", false, false),
            new StreamLabel('a', 1, "spa", "spa 82", true, false),
            new StreamLabel('a', 2, "und", " 83", false, false),
            new StreamLabel('s', 0, "eng", "eng 20", false, false),
            new StreamLabel('s', 1, "eng", "eng 22", false, true)
        ], l);
    }

    [Fact]
    public void FirstKeptAudioIsDefaultWhenNoneMarked()
    {
        var l = TrackLabeler.Label(Title([Track(0x80, "eng", keep: false), Track(0x81, "fre"), Track(0x82, "spa")], []));
        Assert.Equal([true, false], l.Select(x => x.Default).Take(2));
        Assert.Single(l, x => x.Default);
    }

    [Fact]
    public void AtMostOneDefaultAudio()
    {
        var l = TrackLabeler.Label(Title([Track(0x80, "eng", def: true), Track(0x81, "fre", def: true)], []));
        Assert.Single(l, x => x.Default);
    }
}
