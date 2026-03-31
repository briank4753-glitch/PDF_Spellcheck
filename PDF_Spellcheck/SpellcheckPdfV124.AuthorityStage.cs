using System;
using System.Collections.Generic;
using System.Linq;

namespace PDF_Spellcheck
{
    public static partial class SpellcheckPdfV124
    {
        private static void RunAuthorityStage(
            PipelineToken token,
            SpellcheckResult result,
            int connectorStartPage,
            int minLen)
        {
            if (token.SemanticClass == "compound_word")
            {
                AUTH_SAFE_COMPOUND++;
                result.TokenDecisions[token.Raw] = "compound_word";
                return;
            }

            if (OPTION_CODES.Contains(token.SemanticNorm))
            {
                result.SemanticTelemetry[token.SemanticNorm] = "option_code";
                result.TokenDecisions[token.Raw] = "option_code";
                return;
            }

            if (token.InConnectorSection && IsLikelyGarbageTail(token.SemanticNorm))
            {
                result.ConnectorGarbage.Add(token.SemanticNorm);
                if (!result.Pages.ContainsKey(token.SemanticNorm))
                    result.Pages[token.SemanticNorm] = new HashSet<int>();
                result.Pages[token.SemanticNorm].Add(token.PageNo);
                return;
            }

            if (LooksLikeOcrGarbage(token.SemanticNorm))
            {
                TRACE_AUTHORITY_SUPPRESSED++;
                result.TokenDecisions[token.Raw] = "OCR_Garbage";
                return;
            }

            bool isStructural =
                token.SemanticClass == "structural_layout_chain" ||
                token.SemanticClass == "layout_matrix_glue" ||
                token.SemanticClass == "numeric_suffix_identifier" ||
                token.SemanticClass == "connector_namespace" ||
                token.SemanticClass == "connector_layout_glue";

            bool isKnownAbbrev = VOCABULARY["abbrev"].Contains(token.SemanticNorm);
            bool isShortAllLetters = token.SemanticNorm.Length <= 3 && token.SemanticNorm.All(char.IsLetter);

            if (!isStructural && !isKnownAbbrev && !isShortAllLetters)
            {
                token.Match = TryFindBestMatch(token);
            }

            if (token.Match == null)
            {
                if (IsAlpha(token.SemanticNorm) && token.SemanticNorm.Length >= minLen)
                {
                    var authorityReason =
                        ApplyAuthorityLayer(token.SemanticNorm, "unrecognized_word", token.SemanticClass);

                    if (string.IsNullOrWhiteSpace(authorityReason))
                    {
                        TRACE_AUTHORITY_SUPPRESSED++;
                        result.TokenDecisions[token.Raw] = "suppressed_by_authority";
                        return;
                    }

                    RecordMiss(
                        result,
                        token.SemanticNorm,
                        token.PageNo,
                        authorityReason,
                        token.SemanticClass,
                        connectorStartPage,
                        token.Raw,
                        null);

                    result.TokenDecisions[token.Raw] = "unrecognized_word";
                }

                return;
            }

            string classificationReason = ClassifyEditDistanceToken(token.SemanticNorm);
            var finalAuthority = ApplyAuthorityLayer(token.SemanticNorm, classificationReason, token.SemanticClass);

            if (string.IsNullOrWhiteSpace(finalAuthority))
            {
                TRACE_AUTHORITY_SUPPRESSED++;
                result.TokenDecisions[token.Raw] = "suppressed_by_authority";
                return;
            }

            RecordMiss(
                result,
                token.SemanticNorm,
                token.PageNo,
                finalAuthority,
                token.SemanticClass,
                connectorStartPage,
                token.Raw,
                token.Match);

            result.TokenDecisions[token.Raw] = $"{classificationReason}->{token.Match}";
        }

        private static string? TryFindBestMatch(PipelineToken token)
        {
            string? best = null;

            foreach (var candidate in DistinctCandidates(token))
            {
                if (MASTER_VOCAB_CACHE.Contains(candidate))
                    return null;

                var working = NormalizeForEditDistance(candidate);
                var match = FindEditDistanceOneMatch(working, MASTER_VOCAB_CACHE);

                if (match == null && working.Length >= 6 && working.All(char.IsLetter))
                    match = FindEditDistanceTwoMatch(working, MASTER_VOCAB_CACHE);

                if (match == null)
                    continue;

                if (ShouldRejectFragment(working, match))
                    continue;

                int dist = LevenshteinDistance(working, match);
                if (best == null)
                {
                    best = match;
                    token.ReportToken = candidate;
                    token.ForceAccept = dist <= 2 && working.Length >= 5;
                    continue;
                }

                int bestDist = LevenshteinDistance(token.ReportToken, best);
                if (dist < bestDist)
                {
                    best = match;
                    token.ReportToken = candidate;
                    token.ForceAccept = dist <= 2 && working.Length >= 5;
                }
            }

            return best;
        }

        private static void RecordMiss(
            SpellcheckResult result,
            string key,
            int pageNo,
            string authorityReason,
            string? semanticClass,
            int connectorStartPage,
            string rawToken,
            string? correction)
        {
            TraceCSV("ORIGIN",
                "final",
                key,
                "",
                $"raw={rawToken}");


            IncrementMiss(result.Miss, key);

            if (!result.Pages.ContainsKey(key))
                result.Pages[key] = new HashSet<int>();
            result.Pages[key].Add(pageNo);

            if (!result.ZeroMatchPages.ContainsKey(key))
                result.ZeroMatchPages[key] = new HashSet<int>();
            result.ZeroMatchPages[key].Add(pageNo);

            string region = pageNo >= connectorStartPage ? "connector" : "body";
            result.ZeroMatchRegion[key] = region;

            result.SurvivorReasons[key] = authorityReason;
            result.SemanticTelemetry[key] = semanticClass ?? "unknown_semantic";

            if (!string.IsNullOrWhiteSpace(correction))
                result.CorrectionHints[key] = correction;

            if (!VISUAL_HITS.TryGetValue(key, out var set))
            {
                set = new HashSet<int>();
                VISUAL_HITS[key] = set;
            }
            set.Add(pageNo);
        }
    }
}
