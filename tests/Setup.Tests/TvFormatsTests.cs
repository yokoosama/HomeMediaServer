using System.Text.RegularExpressions;
using HomeMediaServer.Setup;
using Xunit;

namespace HomeMediaServer.Setup.Tests;

public sealed class TvFormatsTests
{
    [Theory]
    [InlineData("Movie.2024.1080p.WEB-DL.AAC.x264-GROUP", 3)]
    [InlineData("Show.S01E01.1080p.WEB-DL.DD5.1.H.264-GROUP", 3)]
    [InlineData("[Group] Anime - 01 (1080p HEVC AAC)", 0)]
    [InlineData("Movie.2024.1080p.WEB-DL.x264.DDP5.1-GROUP", 0)]
    [InlineData("Movie.2024.1080p.WEB-DL.x264.AAC.TrueHD.Atmos-GROUP", 0)]
    [InlineData("Movie.2024.2160p.WEB-DL.x264.DV.HDR10.AAC-GROUP", 0)]
    [InlineData("Movie.2024.1080p.WEB-DL.AAC-GROUP", 2)]
    [InlineData("Movie.2024.1080p.WEB-DL.GROUP", 1)]
    [InlineData("Movie.2024.1080p.WEB-DL.AVC2.AACME-GROUP", 1)]
    public void ScoresReleaseTitles(string title, int expected)
    {
        var formats = new TvFormats(name => name == "TV_VIDEO_FORMATS" ? " h264 " : "AAC, AC3, aac");
        Assert.Equal(expected, Score(formats, title));
    }

    [Theory]
    [InlineData("HDR10PLUS", "Movie.HDR10+.mkv")]
    [InlineData("HDR10PLUS", "Movie.HDR10Plus.mkv")]
    [InlineData("HDR10", "Movie.HDR10.mkv")]
    [InlineData("DTSHD", "Movie.DTS-HD.MA.mkv")]
    [InlineData("DTSX", "Movie.DTS:X.mkv")]
    [InlineData("EAC3", "Movie.E-AC3.mkv")]
    [InlineData("EAC3", "Movie.Dolby.Digital.Plus.mkv")]
    public void DistinguishesRelatedFormats(string format, string title)
    {
        var variable = format.StartsWith("HDR", StringComparison.Ordinal) ? "TV_VIDEO_FORMATS" : "TV_AUDIO_FORMATS";
        var formats = new TvFormats(name => name == variable ? format : "");
        Assert.Equal(2, Score(formats, title));
    }

    [Fact]
    public void MissingListsEnableAllFormatsAndEmptyListsEnableNone()
    {
        const string title = "Movie.2024.1080p.WEB-DL.AAC.x264-GROUP";
        Assert.Equal(2, Score(new TvFormats(_ => null), title));
        Assert.Equal(0, Score(new TvFormats(_ => ""), title));
    }

    [Fact]
    public void RejectsUnknownConfigurationValues()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new TvFormats(_ => "h246"));
        Assert.Contains("TV_VIDEO_FORMATS", error.Message);
        Assert.Contains("h246", error.Message);
    }

    private static int Score(TvFormats formats, string title) =>
        formats.Definitions().Where(definition => definition.Format["specifications"].Items().All(condition =>
        {
            var regex = condition["fields"].Items().Single().Text("value");
            return Regex.IsMatch(title, regex) != condition.Flag("negate");
        })).Sum(definition => definition.Score);
}
