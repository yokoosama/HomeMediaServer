internal static class ServiceLogQuery
{
    // Quoted patterns are URI-encoded by Grafana before interpolation into LogQL.
    // Decode inside Loki so paths, quotes, and punctuation are searched literally.
    internal static string Expression { get; } = """
        {service_name=~"$${service}"}
        | decolorize
        | json json_message="message", net_message="Message", json_operation="operation", net_category="Category", json_status="status", json_level="loglevel", net_level="LogLevel", other_level="level", other_message="msg", request_method="State.RequestMethod", request_path="State.RequestPath", request_status="State.StatusCode", operation_id="operation_id", duration_ms="duration_ms", exception="Exception", release="release"
        | logfmt fmt_message="msg", fmt_level="level", fmt_method="method", fmt_path="path", fmt_status="status", fmt_duration="duration", fmt_logger="logger"
        | regexp `(?i)\[(?P<bracket_level>trace|trc|debug|dbg|info|inf|notice|warn|warning|wrn|error|err|critical|crit|fatal|ftl)\]`
        | label_format operation=`{{ or .json_operation (and (or .request_method .fmt_method) "http.request") .net_category }}`,
                       status=`{{ or .json_status .request_status .fmt_status }}`,
                       level=`{{ $$level := lower (or .json_level .net_level .other_level .fmt_level .bracket_level "") }}{{ if eq $$level "trc" }}trace{{ else if eq $$level "dbg" }}debug{{ else if eq $$level "inf" "information" "notice" }}info{{ else if eq $$level "warn" "warning" "wrn" }}warning{{ else if eq $$level "err" }}error{{ else if eq $$level "fatal" "ftl" "crit" }}critical{{ else }}{{ $$level }}{{ end }}`
        | label_format text_match=`{{ $$needle := lower (urldecode "$${search:percentencode}") }}{{ or (contains $$needle (lower (__line__))) (contains $$needle (lower (or .json_message .net_message .other_message .fmt_message ""))) }}`,
                       operation_match=`{{ contains (lower (urldecode "$${operation:percentencode}")) (lower .operation) }}`,
                       status_match=`{{ $$filter := lower (urldecode "$${status:percentencode}") }}{{ or (eq $$filter "") (eq $$filter (lower .status)) }}`,
                       level_match=`{{ $$filter := lower (urldecode "$${level:percentencode}") }}{{ or (eq $$filter "") (eq $$filter .level) }}`
        | text_match="true" | operation_match="true" | status_match="true" | level_match="true"
        | line_format `{{ if or .json_message .net_message .other_message }}{{ or .json_message .net_message .other_message }}{{ else if and .fmt_message (or (eq .service_name "grafana") (eq .service_name "loki") (eq .service_name "alloy")) }}{{ .fmt_message }}{{ with .fmt_method }} · {{ . }}{{ end }}{{ with .fmt_path }} {{ . }}{{ end }}{{ else }}{{ __line__ }}{{ end }}`
        | drop __error__, __error_details__, text_match, operation_match, status_match, level_match, json_message, net_message, json_operation, net_category, json_status, json_level, net_level, other_level, other_message, fmt_message, fmt_level, fmt_status, bracket_level
        """.ReplaceLineEndings(" ");
}
