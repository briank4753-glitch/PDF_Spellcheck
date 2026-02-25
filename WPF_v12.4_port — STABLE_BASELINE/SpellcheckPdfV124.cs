using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// CHECKPOINT:
// v12.4 Guarded Pipeline port in progress.
// Detection → Semantic → Authority staging active.
// No authority logic implemented yet.

namespace PDF_Spellcheck
{
    // Partial port of spellcheck_pdf_v12.4.py
    // Provides core token normalization, dictionary loading, token detection
    // and a spellcheck engine that accepts page texts (page number + text).
    public static class SpellcheckPdfV124
    {
        public static readonly Dictionary<string, HashSet<string>> VOCABULARY = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["phrases"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ["english"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ["technical"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ["abbrev"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ["common_base"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        };

        private static readonly Regex TokenRe = new Regex("[A-Za-z0-9]+(?:[/_\\-][A-Za-z0-9]+)*", RegexOptions.Compiled);

        private static readonly Dictionary<string, string> NormalizeTokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["propilo"] = "propilot",
            ["propilota"] = "propilot",
            ["ropilot"] = "propilot",
            ["distributio"] = "distribution",
            ["daytim"] = "daytime",
            ["onditioner"] = "conditioner",
            ["assenger"] = "passenger",
            ["accessor"] = "accessory",
            ["driveli"] = "driveline",
            ["brak"] = "brake",
            ["saxle"] = "transaxle",
            ["ogger"] = "defogger",
        };

        public static string NormalizeToken(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var t = text.ToLowerInvariant().Trim();
            t = t.Replace("–", "-").Replace("—", "-");
            t = t.Replace("-", "").Replace("/", "").Replace(" ", "");

            if (NormalizeTokens.TryGetValue(t, out var mapped))
                return mapped;

            return t;
        }

        public static HashSet<string> LoadWordList(string path, string bucketName)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException($"{bucketName} dictionary not found: {path}");

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string[] lines;
            try
            {
                lines = File.ReadAllLines(path);
            }
            catch (Exception)
            {
                lines = File.ReadAllLines(path, System.Text.Encoding.Default);
            }

            foreach (var raw in lines)
            {
                var line = raw?.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#")) continue;
                set.Add(NormalizeToken(line));
            }

            VOCABULARY[bucketName].UnionWith(set);
            return set;
        }


        public class SpellcheckResult
        {
            public Dictionary<string, int> Miss { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, HashSet<int>> Pages { get; } = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> SurvivorReasons { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> TokenDecisions { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> CorrectionHints { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> SemanticTelemetry { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        }

        #region DETECTION STAGE
        public static SpellcheckResult SpellcheckTokensWithPages(
            List<(int page, string text)> pageTexts,
            HashSet<string> dictionary,
            HashSet<string> allowTerms,
            int minLen,
            Action<string>? progress = null)
        {
            var result = new SpellcheckResult();

            foreach (var (pageNo, text) in pageTexts)
            {
                // ============================================================
                // 🔍 Observer Progress (SAFE — no semantic impact)
                // ============================================================
                if (progress != null)
                {
                    int total = pageTexts.Count;
                    if (pageNo % 25 == 0 || pageNo == 1 || pageNo == total)
                    {
                        progress($"🔍 Token pass page {pageNo}/{total}...");
                    }
                }
                foreach (Match m in TokenRe.Matches(text ?? string.Empty))
                {
                    var tok = m.Value;
                    if (tok.Length < minLen) continue;

                    var t = BasicClean(tok);
                    var norm = NormalizeToken(tok);
                    var tokenCtx = new TokenContext(tok, norm, pageNo);

                    if (IsPhraseToken(t) || IsPhraseToken(norm)) continue;

                    if (RejectToken(tok, dictionary))
                    {
                        result.TokenDecisions[t] = "rejected_by_heuristic";
                        continue;
                    }

                    // semantic classification happens AFTER structural rejection
                    var semanticClass = ClassifyTokenSemantic(tokenCtx);

                    if (semanticClass != null && !result.SemanticTelemetry.ContainsKey(norm))
                        result.SemanticTelemetry[norm] = semanticClass;

                    if (allowTerms.Contains(t) || allowTerms.Contains(norm))
                    {
                        result.SurvivorReasons[norm] = ApplyAuthorityLayer("allow_listed");

                        result.TokenDecisions[t] = "allow_listed";
                        continue;
                    }

                    if (dictionary.Contains(norm))
                    {
                        result.TokenDecisions[t] = "dictionary_word";
                        continue;
                    }


                    var match = FindEditDistanceOneMatch(norm, dictionary);
                    if (match != null)
                    {
                        result.CorrectionHints[norm] = match;

                        if (!result.Miss.ContainsKey(norm))
                            result.Miss[norm] = 0;

                        result.Miss[norm] += 1;

                        if (!result.Pages.ContainsKey(norm))
                            result.Pages[norm] = new HashSet<int>();

                        result.Pages[norm].Add(pageNo);

                        result.SurvivorReasons[norm] =
                            ApplyAuthorityLayer("edit_distance_typo");

                        result.TokenDecisions[t] =
                            $"edit_distance_typo->{match}";
                        continue;
                    }

                    if (IsAlpha(norm) && norm.Length >= minLen)
                    {
                        if (!result.Miss.ContainsKey(norm))
                            result.Miss[norm] = 0;

                        result.Miss[norm] += 1;

                        if (!result.Pages.ContainsKey(norm))
                            result.Pages[norm] = new HashSet<int>();

                        result.Pages[norm].Add(pageNo);

                        result.SurvivorReasons[norm] =
                            ApplyAuthorityLayer("unrecognized_word");

                        result.TokenDecisions[t] = "unrecognized_word";
                    }
                }
            }

            return result;
        }
        #endregion

        /// <summary>
        /// Authority decision boundary (v12.4 architecture prep).
        /// Right now this just passes through the reason unchanged.
        /// Later this becomes sanitize_reviewer_candidate().
        /// </summary>
        // ============================================================
        // AUTHORITY LAYER — v12.4 STRUCTURE
        // ------------------------------------------------------------
        // This stage decides reviewer visibility and semantic tiering.
        // Detection never suppresses tokens directly.
        // Future expansions:
        //   - connector semantic ladder
        //   - tier classification
        //   - domain split promotion
        // ============================================================
        // 🔒 SEMANTIC FREEZE (v12.4): Detection may classify tokens, but ONLY Authority decides reviewer visibility or suppression.

        #region AUTHORITY STAGE
        private static string ApplyAuthorityLayer(string reason)
        {
            // v12.4 authority policy (first real rule)

            // dictionary words are never survivors
            if (reason == "dictionary_word")
                return null;

            // allow-listed words are suppressed from reviewer output
            if (reason == "allow_listed")
                return null;

            return reason;
        }
        #endregion

        // ============================================================
        // SEMANTIC CLASSIFIER — v12.4 hook (no behavior yet)
        // ============================================================

        #region SEMANTIC CLASSIFICATION
        private static string ClassifyTokenSemantic(TokenContext ctx)
        {
            // future:
            // connector ladder
            // domain split
            // tier promotion

            // Simple semantic starter rule (v12.4-style)

            // treat very short tokens as structural/abbrev candidates
            if (ctx.Norm.Length <= 3)
                return "short_token_candidate";

            return null;

        }
        #endregion

        private static bool IsAlpha(string s) => !string.IsNullOrEmpty(s) && s.All(char.IsLetter);

        private static string BasicClean(string text) => (text ?? string.Empty).ToLowerInvariant().Trim().Replace("–", "-").Replace("—", "-");

        private static bool IsPhraseToken(string word) => !string.IsNullOrEmpty(word) && word.ToLowerInvariant().Contains("phrase_");

        private static bool RejectToken(string tok, HashSet<string> dictionary)
        {
            var t = tok.ToLowerInvariant();
            if (string.IsNullOrEmpty(t)) return true;
            if (t.All(char.IsDigit)) return true;
            if (Regex.IsMatch(t, "^(19|20)\\d{2}$")) return true;
            if (Regex.IsMatch(t, "^[a-z]{1,4}\\d{1,4}$")) return true;
            if (Regex.IsMatch(t, "^\\d+[a-z]+$")) return true;
            if (Regex.IsMatch(t, "^[a-z]+\\d+$")) return true;
            return false;
        }

        private static string FindEditDistanceOneMatch(string token, HashSet<string> dictionary)
        {
            foreach (var w in dictionary)
            {
                if (EditDistanceOne(token, w)) return w;
            }
            return null;
        }

        private static bool EditDistanceOne(string a, string b)
        {
            if (Math.Abs(a.Length - b.Length) > 1) return false;
            if (a.Length == b.Length)
                return a.Zip(b, (x, y) => x == y ? 0 : 1).Sum() == 1;

            if (a.Length + 1 == b.Length)
            {
                for (int i = 0; i < b.Length; i++)
                {
                    if (a == b.Remove(i, 1)) return true;
                }
                return false;
            }

            if (b.Length + 1 == a.Length)
            {
                for (int i = 0; i < a.Length; i++)
                {
                    if (b == a.Remove(i, 1)) return true;
                }
                return false;
            }

            return false;
        }

        #region REPORTING OUTPUT

        public static void WriteTxtReport(string outTxtPath, string pdfName, SpellcheckResult result, int minCount)
        {
            var lines = new List<string>
            {
                $"Spellcheck report: {pdfName}",
                new string('=', 40),
                string.Empty
            };

            foreach (var kv in result.Miss.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key))
            {
                if (kv.Value < minCount) continue;
                var word = kv.Key;
                var count = kv.Value;
                var pages = result.Pages.ContainsKey(word) ? string.Join(",", result.Pages[word].OrderBy(x => x)) : "";
                var reason = result.SurvivorReasons.ContainsKey(word) ? result.SurvivorReasons[word] : "unknown";
                lines.Add($"{word}\t{count}\tpages:{pages}\t{reason}");
            }

            File.WriteAllLines(outTxtPath, lines);
        }
        #endregion
    }
}
