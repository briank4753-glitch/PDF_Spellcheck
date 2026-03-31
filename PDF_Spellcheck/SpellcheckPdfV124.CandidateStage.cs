using System;
using System.Linq;

namespace PDF_Spellcheck
{
    public static partial class SpellcheckPdfV124
    {
        private static bool IsLikelyRealWord(string word)
        {
            if (string.IsNullOrWhiteSpace(word))
                return false;

            // allow technical words that might not be in dict yet
            if (word.Length >= 4 && word.All(char.IsLetter))
                return true;

            return false;
        }

        private static void BuildCandidates(PipelineToken token)
        {
            token.Candidates.Clear();

            // --------------------------------------------------
            // 🔥 LEFT EDGE NORMALIZATION (CRITICAL)
            // --------------------------------------------------
            string workingNorm = token.CurrentNorm;

            if (workingNorm.Length >= 5)
            {
                for (int i = 1; i <= 2; i++)
                {
                    if (workingNorm.Length <= i)
                        continue;

                    var stripped = workingNorm.Substring(i);

                    // only accept if stripped becomes real or decomposable
                    if (
                          MASTER_VOCAB_CACHE.Contains(stripped) ||
                          IsFullyComposedOfKnownWords(stripped) ||
                          // 🔥 NEW: allow "likely compound"
                          TryDecomposeToken(stripped)?.Count >= 2
                          )

                    {
                        Trace($"LEFT_EDGE_STRIP '{workingNorm}' → '{stripped}'");

                        TraceCSV("NORMALIZE", "left_edge_strip",
                            workingNorm,
                            stripped,
                            $"raw={token.Raw}");

                        workingNorm = stripped;
                        break;
                    }
                }
            }

            // 👉 ADD THIS LINE
            token.CurrentNorm = workingNorm;
            AddCandidate(token, token.CurrentNorm);



            // --------------------------------------------------
            // 🛑 EARLY EXIT — FULLY COMPOSED OF REAL WORDS
            // --------------------------------------------------
            var parts = TryDecomposeToken(workingNorm);

            if (parts != null && parts.Count >= 2)
            {
                bool allReal = true;

                if (allReal)
                {
                    Trace($"COMPOUND_REAL_SKIP '{token.CurrentNorm}' → {string.Join("+", parts)}");

                    TraceCSV("COMPOUND", "skip_real",
                        token.CurrentNorm,
                        string.Join("+", parts),
                                    $"raw={token.Raw}");
                }

                // 👇 ONLY here if NOT all real
                foreach (var p in parts)
                    AddCandidate(token, p);
            }

            bool isPureAlpha = token.CurrentNorm.All(char.IsLetter);
            bool hasDigits = token.CurrentNorm.Any(char.IsDigit);
            bool looksGlued = LooksLikeGluedOcrToken(token.Raw) || LooksLikeGluedOcrToken(token.CurrentNorm);

            if (token.InConnectorSection && IsLikelyGarbageTail(token.CurrentNorm))
                return;

            if (hasDigits || looksGlued)
            {
                var tail = ExtractAlphabeticTail(token.CurrentNorm);
                if (!string.IsNullOrWhiteSpace(tail) && tail.Length >= 4)
                    AddCandidate(token, tail);
            }
        }

        private static bool TryResolveCandidatesEarly(PipelineToken token)
        {
            foreach (var candidate in DistinctCandidates(token))
            {
                if (MASTER_VOCAB_CACHE.Contains(candidate))
                {
                    Trace($"CANDIDATE_RESOLVED '{token.CurrentNorm}' → '{candidate}'");
                    TraceCSV("CANDIDATE", "resolved_word", token.CurrentNorm, candidate, $"page={token.PageNo}");
                    return true;
                }

                if (candidate.All(char.IsLetter) && IsFullyComposedOfKnownWords(candidate))
                {
                    Trace($"CANDIDATE_COMPOUND '{token.CurrentNorm}' → '{candidate}'");
                    TraceCSV("CANDIDATE", "resolved_compound", token.CurrentNorm, candidate, $"page={token.PageNo}");
                    return true;
                }
            }

            return false;
        }

        private static void SelectSemanticSeed(PipelineToken token)
        {
            token.SemanticNorm = token.CurrentNorm;

            foreach (var candidate in DistinctCandidates(token))
            {
                // 🔥 prefer decomposable compounds
                var parts = TryDecomposeToken(candidate);
                if (parts != null && parts.Count >= 2)
                {
                    token.SemanticNorm = candidate;
                    return;
                }
            }

            foreach (var candidate in DistinctCandidates(token))
            {
                // then prefer clean alpha words
                if (candidate.All(char.IsLetter) &&
                    candidate.Length >= 4 &&
                    !candidate.Any(char.IsDigit))
                {
                    token.SemanticNorm = candidate;
                    return;
                }
            }
        }
    }
}