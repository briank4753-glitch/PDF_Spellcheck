using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace PDF_Spellcheck
{
    public static partial class SpellcheckPdfV124
    {

        private static bool HasMultipleWordLikeChunks(string norm)
        {
            if (norm.Length < 10)
                return false;

            if (!norm.All(char.IsLetter))
                return false;

            // Count vowel groups (proxy for word segments)
            int groups = Regex.Matches(norm, "[aeiou]+").Count;

            return groups >= 3;
        }

        private static bool IsStrongWordCandidate(string norm)
        {
            if (norm.Length < 4)
                return false;

            // must be purely alphabetic
            if (!norm.All(char.IsLetter))
                return false;

            // must have at least one vowel
            if (!norm.Any(c => "aeiou".Contains(c)))
                return false;

            // reject obvious garbage patterns
            if (Regex.IsMatch(norm, @"^(?:[a-z])\1{2,}"))
                return false;

            // reject weird alternating patterns (ucucuc, abab)
            if (Regex.IsMatch(norm, @"^(..)+$"))
                return false;

            return true;
        }

        private static bool IsDecomposableToken(string norm)
        {
            if (norm.Length < 10)
                return false;

            // must contain ONLY letters (not connector garbage)
            if (!norm.All(char.IsLetter))
                return false;

            // reject obvious garbage patterns
            if (Regex.IsMatch(norm, @"^(?:[a-z])\1{2,}")) // aaa, bbbb
                return false;

            // 🔥 MUST contain at least 2 strong word-like segments
            int wordLikeChunks = Regex.Matches(norm, "[aeiou][a-z]{2,}").Count;

            return wordLikeChunks >= 2;
        }

        private static bool LooksLikeGluedToken(string norm)
        {
            if (norm.Length < 10)
                return false;

            // multiple vowel clusters = multiple words
            int vowelGroups = Regex.Matches(norm, "[aeiou]+").Count;

            if (vowelGroups >= 3)
                return true;

            // long mixed structure
            if (norm.Length >= 12)
                return true;

            return false;
        }


        private static bool LooksLikeOptionCode(string norm)
        {
            if (norm.Length < 3 || norm.Length > 8)
                return false;

            // mostly consonants or repeating patterns
            int vowelCount = norm.Count(c => "aeiou".Contains(c));

            if (vowelCount <= 1)
                return true;

            // repeating pattern like ucucucxx
            if (Regex.IsMatch(norm, @"^(..)+"))
                return true;

            return false;
        }


        private static Dictionary<string, List<string>> RunConnectorRefinement(SpellcheckResult result)
        {
            var refined = new Dictionary<string, List<string>>();

            foreach (var token in result.ConnectorGarbage)
            {
                var words = ExtractEmbeddedWords(token);

                foreach (var w in words)
                {
                    var match = FindEditDistanceOneMatch(w, MASTER_VOCAB_CACHE);

                    if (match != null)
                    {
                        if (!refined.ContainsKey(token))
                            refined[token] = new List<string>();

                        refined[token].Add($"{w} → {match}");
                    }
                }
            }

            foreach (var kv in refined)
            {
                Trace($"CONNECTOR_REFINED '{kv.Key}' → {string.Join(", ", kv.Value)}");
            }
            return refined;
        }

        private static List<string> ExtractEmbeddedWords(string norm)
        {
            var found = new List<string>();

            for (int len = 4; len <= Math.Min(10, norm.Length); len++)
            {
                for (int i = 0; i <= norm.Length - len; i++)
                {
                    var sub = norm.Substring(i, len);

                    if (MASTER_VOCAB_CACHE.Contains(sub))
                    {
                        found.Add(sub);
                    }
                }
            }

            return found.Distinct().ToList();
        }

        private static bool IsLikelySingleWordTypo(string norm)
        {
            if (norm.Length < 6)
                return false;

            // ✅ ED1
            var ed1 = FindEditDistanceOneMatch(norm, MASTER_VOCAB_CACHE);
            if (ed1 != null)
                return true;

            // 🔥 ADD THIS — ED2 for longer words
            if (norm.Length >= 8)
            {
                var ed2 = FindEditDistanceTwoMatch(norm, MASTER_VOCAB_CACHE);
                if (ed2 != null)
                    return true;
            }

            return false;
        }

        private static bool LooksWordLike(string norm)
        {
            if (MASTER_VOCAB_CACHE.Contains(norm))
                return true;

            var ed1 = FindEditDistanceOneMatch(norm, MASTER_VOCAB_CACHE);
            if (ed1 != null && norm.Length <= 10)
                return true;

            return false;
        }

        private static bool ShouldSkipDecomposition(string norm)
        {
            // ✅ exact word
            if (MASTER_VOCAB_CACHE.Contains(norm))
                return true;

            // ✅ short tokens that are likely typos → let ED handle them
            if (norm.Length <= 10)
            {
                var ed1 = FindEditDistanceOneMatch(norm, MASTER_VOCAB_CACHE);
                if (ed1 != null)
                    return true;
            }

            return false;
        }
        private static string? FindDictionarySuffix(string norm)
        {
            // check suffixes length 3–10 (tune as needed)
            for (int len = 3; len <= Math.Min(10, norm.Length - 3); len++)
            {
                var suffix = norm.Substring(norm.Length - len);

                if (MASTER_VOCAB_CACHE.Contains(suffix))
                    return suffix;
            }

            return null;
        }


        private static bool TryDecomposeAndStrip(PipelineToken token)
        {
            var norm = token.CurrentNorm;

            Trace($"DECOMPOSE_CHECK '{norm}'");

            if (ShouldSkipDecomposition(norm))
            {
                Trace($"SKIPPED_BY_ShouldSkipDecomposition '{norm}'");
            }

            if (IsLikelySingleWordTypo(norm))
            {
                Trace($"SKIPPED_BY_SingleWordTypo '{norm}'");
            }

            // 🚫 do not decompose short or clean typo candidates
            if (norm.Length < 8)
                return false;

            // 🚨 unified skip logic (no redundancy)
            if (ShouldSkipDecomposition(norm) || IsLikelySingleWordTypo(norm))
            {
                Trace($"SKIP_DECOMPOSE '{norm}'");
                return false;
            }

            if (!ContainsDictionarySignal(norm) && !HasMultipleWordLikeChunks(norm))
                return false;

            // 🔥 require at least ONE strong word (5+ chars)
            if (!MASTER_VOCAB_CACHE.Any(w => w.Length >= 5 && norm.Contains(w)))
                return false;

            var matches = new List<string>();

            foreach (var word in MASTER_VOCAB_CACHE)
            {
                if (word.Length < 4)
                    continue;

                if (norm.Contains(word, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(word);
                }
                else if (word.Length >= 5)
                {
                    var ed = FindEditDistanceOneMatch(norm, MASTER_VOCAB_CACHE);

                    if (ed != null && ed.Equals(word, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(word);
                    }
                }
            }

            if (matches.Count == 0)
                return false;

            var bestMatch = matches
                .Distinct()
                .OrderByDescending(x => x.Length)
                .ThenByDescending(x => norm.EndsWith(x) ? 1 : 0) // 🔥 prefer suffix
                .ThenBy(x => norm.IndexOf(x))
                .First();

            int idx = norm.IndexOf(bestMatch, StringComparison.OrdinalIgnoreCase);

            if (idx < 0)
                return false;

            // 🚨 🔥 CRITICAL: VALIDATE MATCH BEFORE USING IT

            // Reject weak fragments
            if (bestMatch.Length < 5)
            {
                Trace($"REJECT_DECOMPOSE_SHORT '{bestMatch}' in '{norm}'");
                return false;
            }

            // Reject middle fragments (likely garbage splits)
            if (idx > 0 && idx + bestMatch.Length < norm.Length)
            {
                Trace($"REJECT_DECOMPOSE_MIDDLE '{bestMatch}' in '{norm}'");
                return false;
            }

            var remainder =
                norm.Substring(0, idx) +
                norm.Substring(idx + bestMatch.Length);

            remainder = remainder.Trim();

            Trace($"DECOMPOSE '{norm}' → '{bestMatch}' + '{remainder}'");

            if (string.IsNullOrWhiteSpace(remainder))
            {
                token.SemanticClass = "fully_decomposed";
                return true;
            }
            // Split into left + right
            var left = norm.Substring(0, idx);
            var right = norm.Substring(idx + bestMatch.Length);

            // Clean
            left = left.Trim();
            right = right.Trim();

            // 🔥 Choose the better candidate
            string chosen = "";

            bool leftGood = left.Length >= 4;
            bool rightGood = right.Length >= 4;

            // 🔥 Prefer side that still contains dictionary signal (continue peeling)
            bool leftHasSignal = leftGood && ContainsDictionarySignal(left);
            bool rightHasSignal = rightGood && ContainsDictionarySignal(right);

            // 🔥 PRIORITY ORDER

            if (rightHasSignal)
            {
                chosen = right;
            }
            else if (leftHasSignal)
            {
                chosen = left;
            }
            else if (rightGood && LooksWordLike(right))
            {
                chosen = right;
            }
            else if (leftGood && LooksWordLike(left))
            {
                chosen = left;
            }
            else if (leftGood && rightGood)
            {
                // fallback: take longer side
                chosen = left.Length >= right.Length ? left : right;
            }
            else if (leftGood)
            {
                chosen = left;
            }
            else if (rightGood)
            {
                chosen = right;
            }
            else
            {
                // nothing useful → abort
                Trace($"REJECT_DECOMPOSE_NO_GOOD_SIDE '{norm}'");
                return false;
            }

            Trace($"CHOOSE_SIDE '{norm}' → '{chosen}'");

            // 🚨 STOP if no change
            if (chosen == norm)
            {
                Trace($"STOP_DECOMPOSE_NO_CHANGE '{norm}'");
                return false;
            }

            token.CurrentNorm = chosen;

            return false; // continue loop
        }
        private static bool TryEngineFragmentExit(PipelineToken token)
        {
            var norm = token.CurrentNorm;

            if (norm.StartsWith("ddet") || norm.Contains("ddet"))
            {
                Trace($"ENGINE_FRAGMENT_EXIT '{norm}'");
                token.SemanticClass = "engine_fragment";
                return true;
            }

            return false;
        }

        private static bool TryWdSignalExit(PipelineToken token, SpellcheckResult result)
        {
            var norm = token.CurrentNorm;

            // 🔧 WD-style tokens (start with known prefixes)
            if (norm.Length >= 3 && norm.Length <= 5 &&
                Regex.IsMatch(norm, @"^(g|b|l|r|w|p|m)[a-z]{2,4}$"))
            {
                Trace($"WD_SIGNAL_EXIT '{norm}'");

                token.SemanticClass = "wd_signal";

                result.WdSignals.Add(norm);

                if (!result.Pages.ContainsKey(norm))
                    result.Pages[norm] = new HashSet<int>();

                result.Pages[norm].Add(token.PageNo);

                return true;
            }

            return false;
        }

        private static bool ContainsDictionarySignal(string norm)
        {
            // check substrings of length 4+
            for (int len = 4; len <= Math.Min(10, norm.Length); len++)
            {
                for (int i = 0; i <= norm.Length - len; i++)
                {
                    var sub = norm.Substring(i, len);

                    if (MASTER_VOCAB_CACHE.Contains(sub))
                        return true;
                }
            }

            return false;
        }

        private static bool TryOcrGarbageExit(PipelineToken token)
        {
            var norm = token.CurrentNorm;

            // 🔹 Flag glued candidates (non-destructive)
            if (norm.Length >= 12 && ContainsDictionarySignal(norm))
            {
                token.SemanticClass ??= "glued_multiword_candidate";
            }

            bool isAlpha = Regex.IsMatch(norm, @"^[a-z]+$");

            // --------------------------------------------------
            // 🔥 HIGH ENTROPY DETECTION
            // --------------------------------------------------
            if (norm.Length >= 7 && isAlpha)
            {
                int uniqueChars = norm.Distinct().Count();
                int vowelCount = norm.Count(c => "aeiou".Contains(c));
                double vowelRatio = (double)vowelCount / norm.Length;

                if (uniqueChars >= 6 && (vowelRatio < 0.25 || vowelRatio > 0.8))
                {
                    Trace($"OCR_GARBAGE_STRICT '{norm}'");
                    token.SemanticClass = "ocr_garbage";
                    return true;
                }
            }

            // --------------------------------------------------
            // 🔥 ALPHABET SEQUENCE DETECTOR (PRIMARY FIX)
            // --------------------------------------------------
            if (norm.Length >= 6 && isAlpha)
            {
                int sequential = 0;

                for (int i = 1; i < norm.Length; i++)
                {
                    if (Math.Abs(norm[i] - norm[i - 1]) == 1)
                        sequential++;
                }

                if (sequential >= norm.Length / 2)
                {
                    Trace($"OCR_GARBAGE_ALPHA_SEQUENCE '{norm}'");
                    token.SemanticClass = "ocr_garbage";
                    return true;
                }
            }

            // --------------------------------------------------
            // 🚨 suffix-based garbage detection
            // --------------------------------------------------
            var suffix = FindDictionarySuffix(norm);

            if (norm.Length >= 8 &&
                 suffix != null &&
                 suffix.Length >= 3 &&
                 MASTER_VOCAB_CACHE.Contains(suffix))
            {
                var prefix = norm.Substring(0, norm.Length - suffix.Length);

                int uniqueChars = prefix.Distinct().Count();
                int vowelCount = prefix.Count(c => "aeiou".Contains(c));

                // ✅ skip real word prefixes
                if (LooksWordLike(prefix))
                    return false;

                // 🚨 junk prefix + real suffix
                if (uniqueChars >= 5 && vowelCount <= 2)
                {
                    Trace($"OCR_GARBAGE_SUFFIX_CLUSTER '{norm}' → '{prefix}' + '{suffix}'");
                    token.SemanticClass = "ocr_garbage";
                    return true;
                }
            }

            return false;
        }

        private static bool TryStructuredTokenExit(PipelineToken token)
        {
            var norm = token.CurrentNorm;

            // --------------------------------------------------
            // 🔧 WD CONNECTOR PATTERN (STRICT + SAFE)
            // --------------------------------------------------
            if (Regex.IsMatch(norm, @"^[a-z]{2,3}[a-z]{1,2}(to|ts|cl|rl|rr|av|sb|lg)$"))
            {
                Trace($"STRUCTURED_TOKEN_EXIT '{norm}'");
                token.SemanticClass = "structured_token";
                return true;
            }

            // --------------------------------------------------
            // 🔧 GLUED CONNECTOR CHAINS (fallback)
            // --------------------------------------------------
            if (norm.Length >= 5 && Regex.IsMatch(norm, @"(to|ts)$"))
            {
                Trace($"STRUCTURED_CHAIN_EXIT '{norm}'");
                token.SemanticClass = "structured_token";
                return true;
            }

            return false;
        }

        public static SpellcheckResult SpellcheckTokensWithPages_Modular(
            List<(int page, string text)> pageTexts,
            HashSet<string> allowTerms,
            int minLen,
            int connectorStartPage,
            RunMode runMode,
            Action<string>? progress = null)
        {
            EnsureCoreDictionariesLoaded();
            ResetTrace();
            RebuildMasterVocab();

            var knownTypos = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "test","steeering","contol","countrol","tranceiver","suplly","swith","sens",
                "inteigent","ignitiom","transciever","tranciever","contrller","comunication",
                "seetfront","contorl","recieve","moduel","doide"
            };

            if (DEBUG_TRACE)
                TRACE_MISS_ONLY = new HashSet<string>(knownTypos, StringComparer.OrdinalIgnoreCase);

            var result = new SpellcheckResult();
            int total = pageTexts.Count;

            for (int i = 0; i < total; i++)
            {
                var (pageNo, text) = pageTexts[i];

                bool inConnectorSection = pageNo >= connectorStartPage;
                var docRegion = inConnectorSection ? DocumentRegion.ConnectorViews : DocumentRegion.Body;
                TraceCSV("PAGE_REGION", docRegion.ToString(), pageNo.ToString(), "", "");

                if (progress != null)
                {
                    int index = i;
                    if (index % 25 == 0 || index == 0 || index == total - 1)
                        progress($"🔍 Token pass page {pageNo}/{total}...");
                }

                foreach (Match m in TokenRe.Matches(text ?? string.Empty))
                {
                    var token = CreatePipelineToken(m.Value, pageNo, connectorStartPage);

                    // --------------------------------------------------
                    // 🔧 FORCE EARLY NORMALIZATION FOR DETECTION STAGE
                    // --------------------------------------------------

                    // --------------------------------------------------
                    // 🔧 EXTRACT TRAILING ALPHABETIC TOKEN (CORRECT)
                    // --------------------------------------------------
                    var tailMatch = Regex.Match(token.CurrentNorm, @"[a-zA-Z]{4,}$");

                    if (tailMatch.Success)
                    {
                        token.CurrentNorm = tailMatch.Value.ToLowerInvariant();
                    }

                    TracePipeline("ENTER", token.CurrentNorm, null, null, pageNo);

                    TraceCSV("ORIGIN", "initial",
                        token.CurrentNorm,
                        "",
                        $"raw={token.Raw} page={token.PageNo}");

                    // 🔍 NOW TRACE FINAL FORM
                    TraceCSV("ORIGIN", "final", token.CurrentNorm, "", $"raw={token.Raw}");

                    if (TryHardWordExit(token))
                        continue;

                    if (TryHardCompoundExit(token))
                        continue;

                    // --------------------------------------------------
                    // 🔧 DECOMPOSITION (CONTROLLED MULTI-PASS)
                    // --------------------------------------------------

                    var norm = token.CurrentNorm;

                    if (norm.Length >= 8 && ContainsDictionarySignal(norm))
                    {
                        bool decomposed;
                        int safety = 0;

                        do
                        {
                            decomposed = false;
                            safety++;

                            if (safety > 5)
                                break;

                            var current = token.CurrentNorm;

                            // 🚨 STOP — word-like
                            if (LooksWordLike(current))
                            {
                                Trace($"STOP_DECOMPOSE_WORDLIKE '{current}'");
                                break;
                            }

                            // 🚨 Only decompose strong candidates
                            if (current.Length >= 8 && ContainsDictionarySignal(current))
                            {
                                var before = token.CurrentNorm;

                                TryDecomposeAndStrip(token);

                                var after = token.CurrentNorm;

                                if (!string.Equals(before, after, StringComparison.OrdinalIgnoreCase))
                                {
                                    Trace($"DECOMPOSE_ITER '{before}' → '{after}'");
                                    decomposed = true;
                                }
                            }

                        } while (decomposed);
                    }


                    //if (TryEngineFragmentExit(token))   // 🔥 ADD HERE
                    //    continue;

                    if (TryStructuredTokenExit(token))   // 🔥 NEW
                        continue;

                    if (TryWdSignalExit(token, result))
                        continue;

                    // --------------------------------------------------
                    // 🔥 OPTION CODE EXIT (ADD HERE)
                    // --------------------------------------------------
                    //if (LooksLikeOptionCode(token.CurrentNorm))
                    //{
                    //    Trace($"OPTION_CODE_EXIT '{token.CurrentNorm}'");
                    //    token.SemanticClass = "option_code";
                    //    continue;
                    //}

                    //if (TryOcrGarbageExit(token))   // 🔥 ADD THIS
                    //    continue;

                    //if (TryEarlyConnectorGarbageExit(token, result))
                    //    continue;

                    BuildCandidates(token);

                    if (TryResolveCandidatesEarly(token))
                        continue;

                    Trace($"SURVIVED_DETECTION '{token.CurrentNorm}'");

                    SelectSemanticSeed(token);

                    RunSemanticStage(token, result, knownTypos);

                    RunAuthorityStage(token, result, connectorStartPage, minLen);
                }
            }

            WriteLearningSummary(result);

            var connectorRefined = RunConnectorRefinement(result);
            result.ConnectorRefined = connectorRefined;

            if (DEBUG_TRACE)
                AuditEnglishDictionaryFragments(OutputPathResolver.Resolve("dict_en_fragment_audit.txt"));

            return result;
        }
    }
}
