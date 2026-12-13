using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReviewLoop;

public sealed record NativeReview(string Classification, string Reason)
{
    private static readonly string[] Failures =
    {
        "Reviewer failed to output a response.",
        "Review interrupted.",
        "Review cancelled.",
        "Review canceled."
    };

    private static readonly string[] Findings =
    {
        @"(?ims)^\s*(?:full review comments?|review comments?|review comment)\s*:\s*$.*?^\s*-\s*\[[A-Z]+\d+\]\s+",
        @"(?im)^\s*findings?\s*:\s*$",
        @"(?im)^\s*-\s*\[[A-Z]+\d+\]\s+",
        @"(?im)\bshould be fixed\b",
    };

    private static readonly string[] Clean =
    {
        @"(?im)^\s*(no findings|no issues|no problems|nothing to report)\b",
        @"(?im)^\s*keine\s+(funde|probleme|beanstandungen|regressionen)\b",
        @"(?im)\bno\s+(discrete,?\s+)?((newly\s+)?introduced\s+)?(actionable\s+)?((correctness|runtime|test-breaking)\s+)?(issues?|regressions?|defects?|bugs?|problems?)(\s+or\s+(blocking\s+)?(issues?|regressions?|defects?|bugs?|problems?))?\s+(were\s+)?(found|identified)\b",
        @"(?im)\bno actionable ((correctness|runtime|test-breaking)\s+)?(regressions|findings|issues)\b",
        @"(?im)\bi did not (identify|find)\s+(any|a)\s+(clear,?\s+)?(discrete,?\s+)?((newly\s+)?introduced\s+)?(actionable\s+)?((correctness|runtime|test-breaking)\s+or\s+)+((correctness|runtime|test-breaking)\s+)?(issues?|issue|regressions?|regression|defects?|defect|bugs?|bug|problems?|problem)\b",
        @"(?im)\bi did not (identify|find)\s+(any|a)\s+(clear,?\s+)?(discrete,?\s+)?((newly\s+)?introduced\s+)?(actionable\s+)?((correctness|runtime|test-breaking)\s+)?(issues?|issue|regressions?|regression|defects?|defect|bugs?|bug|problems?|problem)\b",
        @"(?im)\bi found no\b",
        @"(?im)\bno discrete,\s*actionable\b",
        @"(?im)\bwithout introducing a clear\s+(functional\s+)?(correctness\s+)?regression\b",
        @"(?im)\bdo(es)? not introduce a clear,?\s+actionable correctness issue\b",
        @"(?im)\bkeine diskreten,\s*umsetzbaren\b",
        @"(?im)\bkeine umsetzbaren (regressionen|funde|probleme)\b",
    };

    public static NativeReview Classify(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new("invalid", "The native Reviewer returned an empty result.");
        if (Failures.Contains(text.Trim(), StringComparer.InvariantCultureIgnoreCase))
            return new("invalid", "The native Reviewer returned a technical failure result.");

        // Mixed responses are findings. Only ambiguous results need a separate model call.
        if (Findings.Any(pattern => Regex.IsMatch(text, pattern)))
            return new("finding", "The native review contains a deterministic finding signal.");
        if (Clean.Any(pattern => Regex.IsMatch(text, pattern)))
            return new("clean", "The native review contains a deterministic clean signal.");
        return new("ambiguous", "The native review contains no deterministic finding or clean signal.");
    }
}
