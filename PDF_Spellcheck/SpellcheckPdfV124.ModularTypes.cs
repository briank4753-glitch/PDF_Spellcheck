using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace PDF_Spellcheck
{
    public static partial class SpellcheckPdfV124
    {
        private sealed class PipelineToken
        {
            public string Raw { get; init; } = "";
            public string Clean { get; init; } = "";
            public string OriginalNorm { get; init; } = "";
            public string CurrentNorm { get; set; } = "";
            public int PageNo { get; init; }
            public bool InConnectorSection { get; init; }
            public DocumentRegion DocRegion { get; init; }
            public bool OriginalHadDigits { get; init; }

            public List<string> Candidates { get; } = new();
            public string SemanticNorm { get; set; } = "";
            public string? SemanticClass { get; set; }
            public string? EditCandidate { get; set; }
            public string? Match { get; set; }
            public string ReportToken { get; set; } = "";
            public bool ForceAccept { get; set; }
            public bool IsResolved { get; set; } = false;
        }

        private static List<string>? TryDecomposeToken(string norm)
        {
            if (string.IsNullOrWhiteSpace(norm))
                return null;

            // --------------------------------------------------
            // 1️⃣ Peel numeric prefix
            // --------------------------------------------------
            var peeled = Regex.Replace(norm, @"^\d+", "");

            if (peeled.Length >= 4 && peeled != norm)
            {
                return new List<string> { peeled };
            }

            // --------------------------------------------------
            // 2️⃣ Peel leading noise letter (OCR like vdoide → doide)
            // BUT DO NOT RETURN YET
            // --------------------------------------------------
            string working = norm;

            if (norm.Length >= 6 && norm.All(char.IsLetter))
            {
                var trimmed = norm.Substring(1);

                if (trimmed.Length >= 4)
                {
                    working = trimmed;
                }
            }

            // --------------------------------------------------
            // 3️⃣ Try VALIDATED split
            // --------------------------------------------------
            if (working.Length >= 8 && working.All(char.IsLetter))
            {
                for (int i = 4; i <= working.Length - 4; i++)
                {
                    var left = working.Substring(0, i);
                    var right = working.Substring(i);

                    if (MASTER_VOCAB_CACHE.Contains(left) &&
                        MASTER_VOCAB_CACHE.Contains(right))
                    {
                        return new List<string> { left, right };
                    }
                }
            }

            return null;
        }

        private static PipelineToken CreatePipelineToken(
            string raw,
            int pageNo,
            int connectorStartPage)
        {
            var clean = BasicClean(raw);
            var norm = NormalizeToken(clean);
            bool inConnectorSection = pageNo >= connectorStartPage;

            return new PipelineToken
            {
                Raw = raw,
                Clean = clean,
                OriginalNorm = norm,
                CurrentNorm = norm,
                SemanticNorm = norm,
                ReportToken = norm,
                PageNo = pageNo,
                InConnectorSection = inConnectorSection,
                DocRegion = inConnectorSection ? DocumentRegion.ConnectorViews : DocumentRegion.Body,
                OriginalHadDigits = raw.Any(char.IsDigit)
            };
        }

        private static void AddCandidate(PipelineToken token, string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;

            candidate = NormalizeToken(candidate);

            if (string.IsNullOrWhiteSpace(candidate))
                return;

            if (!token.Candidates.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                token.Candidates.Add(candidate);
        }

        private static IEnumerable<string> DistinctCandidates(PipelineToken token)
        {
            return token.Candidates
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }
    }
}
