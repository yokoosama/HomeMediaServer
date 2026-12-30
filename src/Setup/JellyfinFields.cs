namespace HomeMediaServer.Setup;

internal sealed partial class Jellyfin
{
    private static readonly HashSet<string> UserFields = new(StringComparer.Ordinal)
    {
        "AudioLanguagePreference", "CastReceiverId", "DisplayCollectionsView", "DisplayMissingEpisodes",
        "EnableNextEpisodeAutoPlay", "HidePlayedInLatest", "PlayDefaultAudioTrack", "RememberAudioSelections",
        "RememberSubtitleSelections", "SubtitleLanguagePreference", "SubtitleMode",
    };

    private static readonly HashSet<string> DisplayFields = new(StringComparer.Ordinal)
    {
        "IndexBy", "PrimaryImageHeight", "PrimaryImageWidth", "RememberIndexing",
        "RememberSorting", "ScrollDirection", "ShowBackdrop", "ShowSidebar",
        "SortBy", "SortOrder", "ViewType",
    };

    private static readonly HashSet<string> WebFields = new(StringComparer.Ordinal)
    {
        "dashboardTheme", "enableNextVideoInfoOverlay", "enableVideoRemainingTime", "skipBackLength",
        "skipForwardLength", "tvhome", "useEpisodeImagesInNextUpAndResume",
    };

    private static readonly HashSet<string> TriggerFields = new(StringComparer.Ordinal)
    {
        "DayOfWeek", "IntervalTicks", "MaxRuntimeTicks", "TimeOfDayTicks",
        "Type",
    };

    private static readonly Dictionary<string, HashSet<string>> ServerFields = new(StringComparer.Ordinal)
    {
        ["general"] = new(StringComparer.Ordinal)
        {
            "ActivityLogRetentionDays", "AllowClientLogUpload", "CacheSize", "ChapterImageResolution",
            "DisplaySpecialsWithinSeasons", "DummyChapterDuration", "EnableExternalContentInSuggestions", "EnableFolderView",
            "EnableGroupingMoviesIntoCollections", "EnableGroupingShowsIntoCollections", "EnableMetrics", "EnableSlowResponseWarning",
            "ImageExtractionTimeoutMs", "ImageSavingConvention", "InactiveSessionThreshold", "LibraryMetadataRefreshConcurrency",
            "LibraryMonitorDelay", "LibraryScanFanoutConcurrency", "LibraryUpdateDuration", "MaxAudiobookResume",
            "MaxResumePct", "MetadataCountryCode", "MetadataOptions", "MinAudiobookResume",
            "MinResumeDurationSeconds", "MinResumePct", "ParallelImageEncodingLimit", "PreferredMetadataLanguage",
            "QuickConnectAvailable", "RemoteClientBitrateLimit", "SaveMetadataHidden", "ServerName",
            "SlowResponseThresholdMs", "SortRemoveCharacters", "SortRemoveWords", "SortReplaceCharacters",
            "TrickplayOptions", "UICulture",
        },
        ["encoding"] = new(StringComparer.Ordinal)
        {
            "AllowAv1Encoding", "AllowHevcEncoding", "AllowOnDemandMetadataBasedKeyframeExtractionForExtensions", "DeinterlaceDoubleRate",
            "DeinterlaceMethod", "DownMixAudioBoost", "DownMixStereoAlgorithm", "EnableAudioVbr",
            "EnableDecodingColorDepth10Hevc", "EnableDecodingColorDepth10HevcRext", "EnableDecodingColorDepth10Vp9", "EnableDecodingColorDepth12HevcRext",
            "EnableEnhancedNvdecDecoder", "EnableFallbackFont", "EnableHardwareEncoding", "EnableIntelLowPowerH264HwEncoder",
            "EnableIntelLowPowerHevcHwEncoder", "EnableSegmentDeletion", "EnableSubtitleExtraction", "EnableThrottling",
            "EnableTonemapping", "EnableVideoToolboxTonemapping", "EnableVppTonemapping", "EncoderPreset",
            "EncodingThreadCount", "H264Crf", "H265Crf", "HardwareAccelerationType",
            "HardwareDecodingCodecs", "HlsAudioSeekStrategy", "MaxMuxingQueueSize", "PreferSystemNativeHwDecoder",
            "QsvDevice", "SegmentKeepSeconds", "SubtitleExtractionTimeoutMinutes", "ThrottleDelaySeconds",
            "TonemappingAlgorithm", "TonemappingDesat", "TonemappingMode", "TonemappingParam",
            "TonemappingPeak", "TonemappingRange", "VaapiDevice", "VppTonemappingBrightness",
            "VppTonemappingContrast",
        },
        ["network"] = new(StringComparer.Ordinal)
        {
            "AutoDiscovery",
        },
    };
}
