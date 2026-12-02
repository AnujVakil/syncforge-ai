using SyncForge.Core;

namespace SyncForge.Infrastructure;

public static class DiagnosisRules
{
    private record Rule(string Category, string Cause, string Action, bool Retry);
    private static readonly Dictionary<string, Rule> Rules = new(StringComparer.Ordinal)
    {
        ["parse.invalid"] = new("malformed_document", "The document could not be parsed.", "Check the document syntax and resubmit the corrected payload.", false),
        ["x12.invalid"] = new("edi_envelope", "The X12 interchange failed structural validation.", "Check ISA delimiters, envelope control numbers, and the supported transaction profile.", false),
        ["x12.segment_count"] = new("edi_segment_count", "The reported X12 transaction segment count did not match.", "Recalculate SE01 with both ST and SE included, then resubmit.", false),
        ["field.required"] = new("missing_field", "A required canonical field is missing.", "Supply the source value or correct the mapping, then preview the result.", false),
        ["field.type"] = new("invalid_type", "A canonical field has an incompatible type.", "Check the input types and conversion rules.", false),
        ["field.range"] = new("invalid_value", "A business value is outside the supported range.", "Check quantities and monetary fields against the canonical constraints.", false),
        ["document.type"] = new("unsupported_document", "The document type is unsupported or mismatched.", "Check the trading partner document agreement and declared transaction type.", false),
        ["partner.configuration"] = new("unsupported_document", "The partner is unavailable or does not accept the document type.", "Review partner activation and document assignments.", false),
        ["transaction.duplicate"] = new("duplicate", "The document matches a previously ingested payload.", "Inspect the existing transaction rather than resubmitting it.", false),
        ["relationship.invalid"] = new("relationship", "The document references an invalid or missing related record.", "Check the referenced order ID and partner before submitting a correction.", false),
        ["delivery.host_key"] = new("sftp_host_key", "The SFTP host key did not match.", "Verify the pinned fingerprint through the partner's trusted channel before retrying.", true),
        ["delivery.configuration"] = new("delivery_configuration", "An outbound delivery prerequisite failed.", "Check authorized SFTP credentials, directory permissions, and stored output before replaying.", true),
        ["delivery.unavailable"] = new("delivery_unavailable", "The SFTP delivery path was unavailable.", "Check partner connectivity and retry delivery after service returns.", true),
        ["delivery.interrupted"] = new("delivery_unavailable", "The outbound delivery attempt was interrupted.", "Check remote receipt and replay the stored outbound payload if needed.", true),
        ["storage.unavailable"] = new("transient_dependency", "A storage or network dependency was temporarily unavailable.", "Check dependency health and replay only when it is healthy.", true),
        ["database.unavailable"] = new("transient_dependency", "The database was temporarily unavailable.", "Check SQL Server health before replaying the transaction.", true),
        ["processing.lease"] = new("transient_dependency", "The processing worker did not finish before its lease expired.", "Check worker health and look for a scheduled retry before replaying.", true),
        ["queue.poison"] = new("retry_exhausted", "The queue message exhausted its delivery attempts.", "Investigate worker and dependency health before a controlled replay.", true),
        ["processing.failed"] = new("processing_failure", "A processing step failed.", "Inspect validation results and dependency status before deciding whether to replay.", false)
    };
    private static readonly HashSet<string> MappingCodes =
        ["mapping.awaiting_approval", "mapping.array", "mapping.convert", "mapping.repeated_value", "mapping.required",
         "mapping.rule", "mapping.target_required", "mapping.default", "mapping.partner", "mapping.size"];
    private static readonly HashSet<string> IntakeCodes =
        ["csv.limit", "file.encoding", "file.size", "file.type", "format.unknown", "partner.format", "partner.required", "output.format"];

    public static bool IsKnownCode(string code) => Rules.ContainsKey(code) || MappingCodes.Contains(code) || IntakeCodes.Contains(code);

    public static Diagnosis Diagnose(DiagnosisContext input, string fallbackReason)
    {
        var code = input.DeliveryFailure ? input.ErrorCodes.FirstOrDefault(c => c.StartsWith("delivery.", StringComparison.Ordinal)) :
            input.ErrorCodes.FirstOrDefault(c => c == "x12.segment_count") ?? input.ErrorCodes.FirstOrDefault(IsKnownCode);
        var rule = code switch
        {
            "parse.invalid" => new Rule("malformed_document", $"The {input.Format} document could not be parsed.",
                input.Format == Format.Csv ? "Check quoting, column counts, and the header row before resubmitting." :
                "Validate the document syntax and encoding before resubmitting.", false),
            string c when MappingCodes.Contains(c) => new Rule("mapping", "The mapping is missing or incompatible with the input.",
                "Check the applicable mapping version, preview the sample, and obtain approval before replaying.", input.Stage == TransactionStatus.AwaitingMappingApproval),
            string c when Rules.TryGetValue(c, out var match) => match,
            string c when IntakeCodes.Contains(c) => new Rule("invalid_document", "The input or output violated an integration constraint.",
                "Review file format, limits, and partner settings before resubmitting.", false),
            _ when input.DeliveryFailure => Rules["delivery.unavailable"],
            _ => Rules["processing.failed"]
        };
        var evidence = input.ErrorCodes.Where(IsKnownCode).Distinct().Take(30).ToArray();
        var cause = input.Stage == TransactionStatus.DeadLettered && rule.Category == "transient_dependency"
            ? $"Processing retry attempts were exhausted. {rule.Cause}" : rule.Cause;
        var category = input.Stage == TransactionStatus.DeadLettered && rule.Category == "transient_dependency"
            ? "retry_exhausted" : rule.Category;
        return new("Rule-based", cause, evidence, rule.Action, rule.Retry && CanRecommendReplay(input),
            null, true, fallbackReason, category);
    }

    public static bool CanRecommendReplay(DiagnosisContext input) =>
        input.DeliveryFailure || (input.Stage != TransactionStatus.ValidationFailed &&
        !input.ErrorCodes.Any(code => code is "parse.invalid" or "x12.invalid" or "x12.segment_count" or
            "field.required" or "field.type" or "field.range" or "document.type" or "transaction.duplicate" or "relationship.invalid"));
}
