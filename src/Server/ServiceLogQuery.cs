internal static class ServiceLogQuery
{
    private const string Fields = """
        | json json_message="message", net_message="Message", json_operation="operation", net_category="Category", json_status="status", json_level="loglevel", net_level="LogLevel", other_level="level", other_message="msg", request_method="State.RequestMethod", request_path="State.RequestPath", request_status="State.StatusCode", operation_id="operation_id", duration_ms="duration_ms", exception="Exception", release="release"
        | logfmt fmt_message="msg", fmt_level="level", fmt_method="method", fmt_path="path", fmt_status="status", fmt_duration="duration", fmt_logger="logger"
        | regexp `(?i)\[(?P<bracket_level>trace|trc|debug|dbg|info|inf|notice|warn|warning|wrn|error|err|critical|crit|fatal|ftl)\]`
        | label_format operation=`{{ or .json_operation (and (or .request_method .fmt_method) "http.request") .net_category }}`,
                       status=`{{ or .json_status .request_status .fmt_status }}`,
                       level=`{{ $level := lower (or .json_level .net_level .other_level .fmt_level .bracket_level "") }}{{ if eq $level "trc" }}trace{{ else if eq $level "dbg" }}debug{{ else if eq $level "inf" "information" "notice" }}info{{ else if eq $level "warn" "warning" "wrn" }}warning{{ else if eq $level "err" }}error{{ else if eq $level "fatal" "ftl" "crit" }}critical{{ else }}{{ $level }}{{ end }}`
        | drop __error__, __error_details__
        """;

    private const string Message = """
        {{ if or .json_message .net_message .other_message }}{{ or .json_message .net_message .other_message }}{{ else if and .fmt_message (or (eq .service_name "grafana") (eq .service_name "loki") (eq .service_name "alloy")) }}{{ .fmt_message }}{{ with .fmt_method }} · {{ . }}{{ end }}{{ with .fmt_path }} {{ . }}{{ end }}{{ else }}{{ __line__ }}{{ end }}
        """;

    private const string Filters = """
        | label_format text_match=`{{ $needle := lower (urldecode "${search:percentencode}") }}{{ or (contains $needle (lower (__line__))) (contains $needle (lower (or .json_message .net_message .other_message .fmt_message ""))) }}`,
                       operation_match=`{{ contains (lower (urldecode "${operation:percentencode}")) (lower .operation) }}`,
                       status_match=`{{ $filter := lower (urldecode "${status:percentencode}") }}{{ or (eq $filter "") (eq $filter (lower .status)) }}`,
                       level_match=`{{ $filter := lower (urldecode "${level:percentencode}") }}{{ or (eq $filter "") (eq $filter .level) }}`
        | text_match="true" | operation_match="true" | status_match="true" | level_match="true"
        """;

    private const string DropIntermediateFields =
        "| drop text_match, operation_match, status_match, level_match, json_message, net_message, json_operation, net_category, json_status, json_level, net_level, other_level, other_message, fmt_message, fmt_level, fmt_status, bracket_level";

    internal static string GrafanaExpression { get; } =
        Join("""{service_name=~"${service}"}""", "| decolorize", Fields, Filters, "| line_format `" + Message + "`", DropIntermediateFields)
            .Replace("$", "$$");

    internal static string DropdownQuery(int minutes) =>
        Join("""sum by (service_name, operation, status) (count_over_time({service_name=~".+"}""",
            Fields, "| keep service_name, operation, status", $"[{minutes}m]))");

    internal static string DashboardQuery(string? service, string operation, string status, string level, string search)
    {
        var selector = service is null ? """{service_name=~".+"}""" : $$"""{service_name="{{service}}"}""";
        // Encode into a restricted alphabet before inserting a literal into a LogQL template.
        var filters = Filters.Replace(
                "contains (lower (urldecode \"${operation:percentencode}\")) (lower .operation)",
                "or (eq \"${operation:percentencode}\" \"\") (eq (lower (urldecode \"${operation:percentencode}\")) (lower .operation))")
            .Replace("${search:percentencode}", Uri.EscapeDataString(search))
            .Replace("${operation:percentencode}", Uri.EscapeDataString(operation))
            .Replace("${status:percentencode}", Uri.EscapeDataString(status))
            .Replace("${level:percentencode}", Uri.EscapeDataString(level));
        var displayMessage = Message.Replace("{{ else }}{{ __line__ }}", "");
        return Join(selector, Fields, filters, "| label_format display_message=`" + displayMessage + "`", DropIntermediateFields);
    }

    private static string Join(params string[] parts) => string.Join(' ', parts).ReplaceLineEndings(" ");
}
