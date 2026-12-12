using Sout.Core.Meetings;
using Xunit;

namespace Sout.Tests;

public class MeetingReviewTests
{
    private static MeetingSegment Clip(long start, long end, string text, MeetingTrack track = MeetingTrack.You)
        => new(Guid.NewGuid(), track, start * 16, end * 16, text);

    [Fact]
    public void HighlightsStayWithMeetingUntilRemoved()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new MeetingStore(root.FullName);
            var meeting = new MeetingRecord();
            store.SaveRecord(meeting);
            var id = Guid.NewGuid();
            store.SaveHighlights(meeting.Id, new() { id });
            Assert.Contains(id, new MeetingStore(root.FullName).LoadHighlights(meeting.Id));
            Assert.Empty(store.LoadHighlights(Guid.NewGuid()));
            store.SaveHighlights(meeting.Id, new());
            Assert.Empty(store.LoadHighlights(meeting.Id));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void CountsOverlapOnlyOncePerTrack()
    {
        var times = MeetingReview.TalkSeconds(new[] { Clip(500, 1500, "two"), Clip(0, 1000, "one"),
            Clip(0, 1000, "yes", MeetingTrack.Them), Clip(1500, 4000, " "), Clip(500, 100, "bad") });
        Assert.Equal((1.5, 1.0), times);
    }

    [Fact]
    public void CaptionsAreOrderedAndKeepLabelsAndUnicode()
    {
        var result = MeetingReview.Subtitles(new[] { Clip(3600123, 3601000, "café\n\nnow") with { SpeakerLabel = "Jo" },
            Clip(0, 500, "hi", MeetingTrack.Them), Clip(10, 10, "bad") }, true).ReplaceLineEndings("\n");
        Assert.Equal("1\n00:00:00,000 --> 00:00:00,500\nThem: hi\n\n2\n01:00:00,123 --> 01:00:01,000\nJo: café now\n\n", result);
    }

    [Fact]
    public void SplitsLongMonologuesWithinSegment()
    {
        var text = string.Join(" ", Enumerable.Repeat("hello", 20));
        var result = MeetingReview.Subtitles(new[] { Clip(0, 11900, text) }, false);
        Assert.Contains("00:00:07,200 --> 00:00:11,900", result);
        Assert.DoesNotContain("You:", result);
        Assert.Equal(20, result.Split("hello").Length - 1);
    }
}
