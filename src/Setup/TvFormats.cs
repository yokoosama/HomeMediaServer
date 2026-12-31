using System.Text.Json.Nodes;

namespace HomeMediaServer.Setup;

internal sealed class TvFormats
{
    private static readonly Dictionary<string, string> Video = new(StringComparer.OrdinalIgnoreCase)
    {
        ["H264"] = @"[hx][. _-]?264|AVC",
        ["HEVC"] = @"[hx][. _-]?265|HEVC",
        ["AV1"] = "AV1",
        ["VP9"] = "VP9",
        ["MPEG2"] = @"MPEG[. _-]?2",
        ["MPEG4"] = "XviD|DivX",
        ["HDR10"] = @"HDR[. _-]?10(?![+]|[. _-]?Plus\b)",
        ["HDR10PLUS"] = @"HDR[. _-]?10(?:[+]|[. _-]?Plus\b)",
        ["DOLBYVISION"] = @"Dolby[. _-]?Vision|DoVi|DV",
        ["HLG"] = "HLG"
    };

    private static readonly Dictionary<string, string> Audio = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AAC"] = @"(?:HE[. _-]?)?AAC(?:[. _-]?LC)?",
        ["AC3"] = @"(?<!\be[. _-])AC[. _-]?3|DD(?![+]|[. _-]?Plus\b)(?:[257]\.[01])?|Dolby[. _-]?Digital(?![+]|[. _-]?Plus\b)",
        ["EAC3"] = @"E[. _-]?AC[. _-]?3|DDP(?:[257]\.[01])?|DD[+]|(?:DD|Dolby[. _-]?Digital)[. _-]?Plus",
        ["TRUEHD"] = @"True[. _-]?HD",
        ["ATMOS"] = "Atmos",
        ["DTS"] = @"DTS(?![. _:-]?(?:HD|X)(?![a-z]))",
        ["DTSHD"] = @"DTS[. _-]?HD",
        ["DTSX"] = @"DTS[. _:-]?X",
        ["FLAC"] = "FLAC",
        ["PCM"] = "LPCM|PCM",
        ["OPUS"] = "Opus",
        ["MP3"] = "MP3",
        ["VORBIS"] = "Vorbis"
    };

    private readonly string unsupported;
    private readonly string supportedVideo;
    private readonly string supportedAudio;

    internal TvFormats(Func<string, string?> env)
    {
        var video = Read(env, "TV_VIDEO_FORMATS", Video);
        var audio = Read(env, "TV_AUDIO_FORMATS", Audio);
        unsupported = Pattern(Video.Where(pair => !video.Contains(pair.Key))
            .Concat(Audio.Where(pair => !audio.Contains(pair.Key))));
        supportedVideo = Pattern(Video.Where(pair => video.Contains(pair.Key)));
        supportedAudio = Pattern(Audio.Where(pair => audio.Contains(pair.Key)));
    }

    private static HashSet<string> Read(Func<string, string?> env, string name, Dictionary<string, string> catalog)
    {
        var value = env(name);
        if (value is null or "__all__")
            return catalog.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var formats = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = formats.Where(format => !catalog.ContainsKey(format)).Order().ToArray();
        if (unknown.Length != 0)
            throw new InvalidOperationException($"{name}: unknown formats {string.Join(", ", unknown)}. See .env.example.");
        return formats;
    }

    private const string Never = "(?!)";

    private static string Pattern(IEnumerable<KeyValuePair<string, string>> formats)
    {
        var aliases = formats.Select(pair => pair.Value).ToArray();
        return aliases.Length == 0 ? Never : $@"(?i)(?<![a-z0-9])(?:{string.Join('|', aliases)})(?![a-z0-9])";
    }

    internal IEnumerable<(JsonObject Format, int Score)> Definitions()
    {
        var noUnsupported = Condition("Excluded TV format", unsupported, negate: true);
        yield return (Format("TV formats - fallback preference", noUnsupported), unsupported == Never ? 0 : 1);
        yield return (Format("TV formats - video", noUnsupported, Condition("Supported video", supportedVideo)), 1);
        yield return (Format("TV formats - audio", noUnsupported, Condition("Supported audio", supportedAudio)), 1);
    }

    private static object Condition(string name, string value, bool negate = false) => new
    {
        name, implementation = "ReleaseTitleSpecification", negate, required = true,
        fields = new[] { new { name = "value", value } }
    };

    private static JsonObject Format(string name, params object[] specifications) =>
        Json.Object(new { name, includeCustomFormatWhenRenaming = false, specifications });

    internal void Apply(Request request)
    {
        var existing = request("customformat").Items().ToArray();
        var scores = new Dictionary<int, int>();
        foreach (var (desired, score) in Definitions())
        {
            var current = existing.SingleOrDefault(format =>
                format.Text("name").Equals(desired.Text("name"), StringComparison.OrdinalIgnoreCase));
            if (current is null)
                current = request("customformat", desired)!.AsObject();
            else if (!Matches(current, desired))
            {
                desired["id"] = current["id"]!.DeepClone();
                request($"customformat/{current.Text("id")}", desired, "PUT");
            }
            scores.Add(current["id"]!.GetValue<int>(), score);
        }

        // Creating a format adds an entry to each quality profile. Read profiles afterwards.
        foreach (var profile in request("qualityprofile").Items())
        {
            var items = profile["formatItems"]!.AsArray();
            var changed = false;
            foreach (var (id, score) in scores)
            {
                var item = items.Items().SingleOrDefault(item => item["format"]!.GetValue<int>() == id);
                if (item is null)
                {
                    items.Add(Json.Object(new { format = id, score }));
                    changed = true;
                }
                else if (item["score"]!.GetValue<int>() != score)
                {
                    item["score"] = score;
                    changed = true;
                }
            }

            if (changed)
                request($"qualityprofile/{profile.Text("id")}", profile, "PUT");
        }
    }

    private static bool Matches(JsonObject current, JsonObject desired)
    {
        static IEnumerable<(string Name, string Implementation, bool Negate, bool Required, string Value)> Conditions(JsonObject format) =>
            format["specifications"].Items().Select(item => (item.Text("name"), item.Text("implementation"),
                item.Flag("negate"), item.Flag("required"),
                item["fields"].Items().SingleOrDefault(field => field.Text("name") == "value").Text("value")));

        return !current.Flag("includeCustomFormatWhenRenaming") &&
            Conditions(current).SequenceEqual(Conditions(desired));
    }
}
