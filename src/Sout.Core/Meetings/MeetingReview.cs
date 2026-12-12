using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Sout.Core.Meetings;

public static class MeetingReview
{
    private const int Rate = MeetingTranscriptFormatter.SampleRate;

    private static string Stamp(long ms) => FormattableString.Invariant(
        $"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}");

    public static string Subtitles(IEnumerable<MeetingSegment> source, bool dual)
    {
        var cues = new List<(long Start, long End, string Text)>();
        foreach (var segment in Timed(source))
        {
            var speaker = segment.EffectiveSpeakerLabel(dual);
            var prefix = speaker.Length == 0 ? "" : speaker.ReplaceLineEndings(" ") + ": ";
            var text = string.Join(" ", segment.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            long start = segment.AudioStartSample / (Rate / 1000);
            long duration = Math.Max(1, segment.AudioEndSample / (Rate / 1000) - start);
            // Approximate internal cue boundaries by character position; no word timestamps are available.
            for (int pos = 0; pos < text.Length;)
            {
                int end = Math.Min(pos + 72, text.Length);
                if (end < text.Length)
                {
                    int space = text.LastIndexOf(' ', end, end - pos);
                    if (space > pos) end = space + 1;
                    else if (char.IsLowSurrogate(text[end])) end--;
                }
                long from = start + duration * pos / text.Length;
                long to = start + duration * end / text.Length;
                cues.Add((from, Math.Max(from + 1, to), prefix + text[pos..end].Trim()));
                pos = end;
            }
        }
        var output = new StringBuilder();
        int index = 0;
        foreach (var cue in cues.OrderBy(c => c.Start))
        {
            output.AppendLine((++index).ToString()).Append(Stamp(cue.Start)).Append(" --> ")
                .AppendLine(Stamp(cue.End)).AppendLine(cue.Text).AppendLine();
        }
        return output.ToString();
    }

    private static IEnumerable<MeetingSegment> Timed(IEnumerable<MeetingSegment> source) =>
        source.Where(s => !string.IsNullOrWhiteSpace(s.Text) && s.AudioStartSample >= 0 &&
            s.AudioEndSample > s.AudioStartSample).OrderBy(s => s.AudioStartSample);

    public static (double You, double Them) TalkSeconds(IEnumerable<MeetingSegment> source)
    {
        // Merge overlapping recognition windows separately for each track.
        long[] ends = new long[2], totals = new long[2];
        foreach (var segment in Timed(source))
        {
            int i = segment.Track == MeetingTrack.You ? 0 : 1;
            var start = Math.Max(ends[i], segment.AudioStartSample);
            if (segment.AudioEndSample <= start) continue;
            totals[i] += segment.AudioEndSample - start;
            ends[i] = segment.AudioEndSample;
        }
        return (totals[0] / (double)Rate, totals[1] / (double)Rate);
    }
}
