using DvdMenus.Convert.Analysis;

namespace DvdMenus.Convert.Encoding;

/// <summary>Language, name and disposition of one output audio or subtitle stream.</summary>
/// <param name="Kind">'a' for audio, 's' for subtitle.</param>
/// <param name="OutputIndex">Index among the output streams of that kind (the N of <c>-metadata:s:a:N</c>).</param>
/// <param name="Language">ISO 639-2 code, "und" when unknown.</param>
public sealed record StreamLabel(char Kind, int OutputIndex, string Language, string Title, bool Default, bool Forced);

/// <summary>Decides the metadata of the kept tracks of a title.</summary>
public static class TrackLabeler
{
    /// <summary>
    /// Labels of the kept audio tracks, then the kept subtitle tracks, each in disc order. At most one
    /// audio track is default (the first the plan marks default, else the first kept); subtitles are never
    /// default; forced tracks carry the forced disposition.
    /// </summary>
    public static IReadOnlyList<StreamLabel> Label(PlannedTitle t)
    {
        var labels = new List<StreamLabel>();
        var audio = t.Audio.Where(a => a.Keep).ToList();
        int defaultAudio = audio.FindIndex(a => a.Default);
        if (defaultAudio < 0 && audio.Count > 0)
        {
            defaultAudio = 0;
        }

        for (int i = 0; i < audio.Count; i++)
        {
            labels.Add(new StreamLabel('a', i, Lang(audio[i]), audio[i].Title, i == defaultAudio, false));
        }

        var subs = t.Subtitles.Where(s => s.Keep).ToList();
        for (int i = 0; i < subs.Count; i++)
        {
            labels.Add(new StreamLabel('s', i, Lang(subs[i]), subs[i].Title, false, subs[i].Forced));
        }

        return labels;
    }

    private static string Lang(PlannedTrack t) => string.IsNullOrEmpty(t.Lang6392) ? "und" : t.Lang6392;
}
