using System;
using System.Text.RegularExpressions;

namespace PDF_Spellcheck
{
    public static partial class SpellcheckPdfV124
    {
        private static bool TryHardWordExit(PipelineToken token)
        {
            if (!MASTER_VOCAB_CACHE.Contains(token.CurrentNorm))
                return false;

            Trace($"KNOWN_WORD_EARLY_EXIT '{token.CurrentNorm}'");
            TraceCSV("PIPELINE", "known_word_early", token.CurrentNorm, "", $"page={token.PageNo}");
            return true;
        }

        private static bool TryHardCompoundExit(PipelineToken token)
        {
            var norm = token.CurrentNorm;

            // --------------------------------------------------
            // 🔧 EXTRACT TRAILING ALPHABETIC TOKEN (CRITICAL FIX)
            // --------------------------------------------------
            var tailMatch = Regex.Match(norm, @"[a-zA-Z]{4,}$");

            if (!tailMatch.Success)
                return false;

            string working = tailMatch.Value.ToLowerInvariant();

            // 🔍 DEBUG
            if (working.StartsWith("a"))
            {
                Trace($"DEBUG_COMPOUND norm='{norm}' working='{working}'");
            }

            // --------------------------------------------------
            // 🔧 PREFIX STRIP
            // --------------------------------------------------
            if (working.Length >= 6)
            {
                var first = working.Substring(0, 1);

                if (first == "a" || first == "b" || first == "c")
                {
                    var candidate = working.Substring(1);

                    if (candidate.Length >= 5)
                    {
                        Trace($"PREFIX_STRIP '{working}' → '{candidate}'");
                        working = candidate;
                    }
                }
            }

            // --------------------------------------------------
            // 🧩 DECOMPOSE
            // --------------------------------------------------
            var parts = TryDecomposeToken(working);

            if (parts == null || parts.Count < 2)
                return false;

            if (!parts.All(p => IsVocabularyToken(p)))
                return false;

            Trace($"COMPOUND_HARD_EXIT '{norm}' → {string.Join("+", parts)}");

            token.SemanticClass = "compound_word";

            return true;
        }
        private static bool TryEarlyConnectorGarbageExit(PipelineToken token, SpellcheckResult result)
        {
            if (!token.InConnectorSection)
                return false;

            if (!IsLikelyGarbageTail(token.CurrentNorm))
                return false;

            Trace($"CONNECTOR_GARBAGE_CAPTURE '{token.CurrentNorm}' page={token.PageNo}");
            result.ConnectorGarbage.Add(token.CurrentNorm);

            if (!result.Pages.ContainsKey(token.CurrentNorm))
                result.Pages[token.CurrentNorm] = new HashSet<int>();

            result.Pages[token.CurrentNorm].Add(token.PageNo);
            return true;
        }
    }
}
