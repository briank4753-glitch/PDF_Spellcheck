using ExcelDataReader.Log.Logger;
using iText.IO.Codec.Brotli.Dec;
using MS.WindowsAPICodePack.Internal;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using UglyToad.PdfPig.Tokens;
using static iText.StyledXmlParser.Jsoup.Select.Evaluator;
using static PDF_Spellcheck.SpellcheckPdfV124;
using MediaBrushes = System.Windows.Media.Brushes;

// ============================================================
// SPELLCHECK v12.5.1 — EDIT DISTANCE PRECEDENCE FREEZE
// Engine lineage: SpellcheckPdfV124
// ============================================================
//
// v12.5.1 POLICY
// --------------
// • Edit-distance precedence enforced over structural suppression.
// • Semantic classification ordering unchanged.
// • Authority ladder ordering unchanged except precedence guard.
// • No reviewer-visible suppression of edit-distance typos.
//
// FREEZE STATUS:
// Detection, Semantic, Authority precedence locked.
//
// ============================================================

namespace PDF_Spellcheck
{
    // Partial port of spellcheck_pdf_v12.4.py
    // Provides core token normalization, dictionary loading, token detection
    // and a spellcheck engine that accepts page texts (page number + text).
    public static class SpellcheckPdfV124
    {
        public static readonly Dictionary<string, HashSet<string>> VOCABULARY =
             new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
             {
                 ["english"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                 ["technical"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                 ["abbrev"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                 ["common_base"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                 ["whitelist"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                 ["option_codes"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),  // ✅ ADD
             };

        public static void AuditEnglishDictionaryFragments(string outputPath)
        {
            var english = VOCABULARY["english"];

            var lines = new List<string>();
            lines.Add("word\tlength\tprefix_count\texample_extensions");

            foreach (var word in english.OrderBy(w => w))
            {
                if (word.Length > 4)
                    continue;

                // Count how many longer words start with this word
                var matches = english
                    .Where(w => w.Length > word.Length &&
                                w.StartsWith(word, StringComparison.OrdinalIgnoreCase))
                    .Take(10)
                    .ToList();

                int count = english.Count(w =>
                    w.Length > word.Length &&
                    w.StartsWith(word, StringComparison.OrdinalIgnoreCase));

                if (count >= 5) // threshold — adjust if needed
                {
                    string examples = string.Join(", ", matches);
                    lines.Add($"{word}\t{word.Length}\t{count}\t{examples}");
                }
            }

            File.WriteAllLines(outputPath, lines);
        }

        private static bool _coreDictsLoaded = false;

        public static void MarkCoreDictionariesLoaded()
        {
            _coreDictsLoaded = true;
        }

        public static void EnsureCoreDictionariesLoaded()
        {
            // Keep the call site unchanged, but turn it into a validation-only guard.
            if (_coreDictsLoaded) return;

            bool hasEnglish = VOCABULARY.TryGetValue("english", out var en) && en.Count > 0;
            bool hasTechnical = VOCABULARY.TryGetValue("technical", out var te) && te.Count > 0;
            bool hasAbbrev = VOCABULARY.TryGetValue("abbrev", out var ab) && ab.Count > 0;
            bool hasWhitelist = VOCABULARY.TryGetValue("whitelist", out var wl) && wl.Count > 0;

            if (hasEnglish && hasTechnical && hasAbbrev && hasWhitelist)
            {
                _coreDictsLoaded = true;

                if (DEBUG_TRACE)
                    Trace($"DICT_GUARD OK en={en.Count} tech={te.Count} abbrev={ab.Count} white={wl.Count}");

                return;
            }

            throw new InvalidOperationException(
                $"Core dictionaries not loaded. " +
                $"english={hasEnglish}, technical={hasTechnical}, abbrev={hasAbbrev}, whitelist={hasWhitelist}"
            );
        }

        // ============================================================
        // ⚡ NORMALIZATION CACHE — Observer Safe (Performance Only)
        // ============================================================
        private static readonly Dictionary<string, string> NORMALIZED_CACHE =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ============================================================
        // 🧾 DEBUG TRACE — Observer only (no semantic impact)
        // ============================================================
        public static bool DEBUG_TRACE = false;
        private static readonly List<string> TRACE = new List<string>();

        // ============================================================
        // 🧠 LEARNING MODE SWITCH — Freeze Safe
        // ============================================================
        public static bool LEARNING_TELEMETRY = true;

        // ============================================================
        // 🔢 TRACE COUNTERS — Observer Only
        // ============================================================
        private static int TRACE_TOTAL_TOKENS = 0;
        private static int TRACE_REJECTED = 0;
        private static int TRACE_EDIT_DISTANCE = 0;
        private static int TRACE_AUTHORITY_SUPPRESSED = 0;

        // ============================================================
        // 🧭 AUTHORITY TELEMETRY COUNTERS (Observer Only)
        // ============================================================
        public static int AUTH_SCHEMA_GLUE = 0;
        public static int AUTH_STOPWORD_GLUE = 0;
        public static int AUTH_SAFE_COMPOUND = 0;
        public static int AUTH_STRUCTURAL_SUPPRESS = 0;
        public static int AUTH_GLUED_ABBREV = 0;
        public static int AUTH_TIER0_BYPASS = 0;

        // ============================================================
        // 🧭 MANUFACTURER HIGH CONFIDENCE POLICY (v12.5)
        // ============================================================
        private const int MANUFACTURER_HIGH_CONFIDENCE_THRESHOLD = 10;

        public static int ManufacturerHighConfidenceThreshold
        {
            get { return MANUFACTURER_HIGH_CONFIDENCE_THRESHOLD; }
        }



        private static void Trace(string msg)
        {
            if (!DEBUG_TRACE) return;
            TRACE.Add(msg);
        }

        public static readonly List<string> TRACE_CSV = new();

        private static void TraceCSV(
            string stage,
            string idType,
            string token,
            string classification,
            string detail = "")
        {
            string Safe(string s) => $"\"{s?.Replace("\"", "\"\"")}\"";

            TRACE_CSV.Add(
                $"{Safe(stage)},{Safe(idType)},{Safe(token)},{Safe(classification)},{Safe(detail)}"
            );
        }

        private static int FindConnectorStartPage(
            List<(int page, string text)> pageTexts)
        {
            foreach (var (pageNo, text) in pageTexts)
            {
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                var normalized = text.ToLowerInvariant();

                // robust detection
                if (normalized.Contains("connector views"))
                {
                    return pageNo;
                }
            }

            // fallback if not found
            return int.MaxValue; // effectively "no connector section"
        }

        public static void LoadOptionCodesFromList(IEnumerable<string> codes)
        {
            if (!VOCABULARY.ContainsKey("option_codes"))
                VOCABULARY["option_codes"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            VOCABULARY["option_codes"].Clear();

            foreach (var c in codes ?? Array.Empty<string>())
            {
                var norm = NormalizeToken(c);
                if (!string.IsNullOrWhiteSpace(norm))
                    VOCABULARY["option_codes"].Add(norm);
            }

            // do NOT add option_codes into MASTER_VOCAB_CACHE (keep separate)
            // but cache rebuild is fine if you want consistency for other dicts:
            RebuildMasterVocab();

            if (DEBUG_TRACE)
                Trace($"OPTION_CODES loaded={VOCABULARY["option_codes"].Count}");
        }

        public static void ResetTrace()
        {
            if (!DEBUG_TRACE) return;

            TRACE.Clear();
            TRACE_CSV.Clear();
            NORMALIZED_CACHE.Clear();

            TRACE_TOTAL_TOKENS = 0;
            TRACE_REJECTED = 0;
            TRACE_EDIT_DISTANCE = 0;
            TRACE_AUTHORITY_SUPPRESSED = 0;

            AUTH_SCHEMA_GLUE = 0;
            AUTH_STOPWORD_GLUE = 0;
            AUTH_SAFE_COMPOUND = 0;
            AUTH_STRUCTURAL_SUPPRESS = 0;
            AUTH_GLUED_ABBREV = 0;
            AUTH_TIER0_BYPASS = 0;

            Trace($"ABBREV_HAS infr={VOCABULARY["abbrev"].Contains("infr")}");
            Trace($"ABBREV_HAS inrl={VOCABULARY["abbrev"].Contains("inrl")}");
            Trace($"TECH_HAS lhair={VOCABULARY["technical"].Contains("lhair")}");
            Trace($"MASTER_HAS lhair={MASTER_VOCAB_CACHE.Contains("lhair")}");
        }


        // ============================================================
        // 📊 LEARNING SUMMARY — v12.5 Observer Only
        // ============================================================
        private static void WriteLearningSummary(SpellcheckResult result)
        {
            if (!DEBUG_TRACE) return;

            int total = result.ManufacturerCounts.Count;

            int namespaceConfirmed =
                result.ManufacturerNamespaceHits.Count;

            int highConfidence =
                result.ManufacturerNamespaceHits
                    .Count(kv => kv.Value >= MANUFACTURER_HIGH_CONFIDENCE_THRESHOLD);

            int lowConfidence =
                result.ManufacturerNamespaceHits
                    .Count(kv => kv.Value < MANUFACTURER_HIGH_CONFIDENCE_THRESHOLD);

            int freeform =
                total - namespaceConfirmed;

            Trace("");
            Trace("==================================================");
            Trace("LEARN_SUMMARY");
            Trace($"manufacturer_total={total}");
            Trace($"manufacturer_namespace_confirmed={namespaceConfirmed}");
            Trace($"manufacturer_namespace_high_confidence={highConfidence}");
            Trace($"manufacturer_namespace_low_confidence={lowConfidence}");
            Trace($"manufacturer_freeform_detected={freeform}");
            Trace("==================================================");

            // --------------------------------------------------
            // 🔥 NAMESPACE HEATMAP — Observer Only (v12.5.1)
            // Shows strongest connector manufacturers by namespace hits
            // --------------------------------------------------
            Trace("TOP_NAMESPACE_MANUFACTURERS");

            foreach (var kv in result.ManufacturerNamespaceHits
                .OrderByDescending(kv => kv.Value)
                .Take(10))
            {
                Trace($"{kv.Key.ToUpperInvariant()}={kv.Value}");
            }

            TraceCSV("SUMMARY", "manufacturer_total", total.ToString(), "", "");
            TraceCSV("SUMMARY", "manufacturer_namespace_confirmed", namespaceConfirmed.ToString(), "", "");
            TraceCSV("SUMMARY", "manufacturer_namespace_high_confidence", highConfidence.ToString(), "", "");
            TraceCSV("SUMMARY", "manufacturer_namespace_low_confidence", lowConfidence.ToString(), "", "");
            TraceCSV("SUMMARY", "manufacturer_freeform_detected", freeform.ToString(), "", "");
        }

        public static void WriteInternalTrace(string path)
        {
            if (!DEBUG_TRACE) return;

            TRACE.Add("");
            TRACE.Add("==================================================");
            TRACE.Add("TRACE SUMMARY");
            TRACE.Add("--------------------------------------------------");
            TRACE.Add($"total_tokens_seen={TRACE_TOTAL_TOKENS}");
            TRACE.Add($"total_rejected={TRACE_REJECTED}");
            TRACE.Add($"total_edit_distance_hits={TRACE_EDIT_DISTANCE}");
            TRACE.Add($"total_authority_suppressed={TRACE_AUTHORITY_SUPPRESSED}");
            TRACE.Add("==================================================");

            File.WriteAllLines(path, TRACE);
        }

        // ============================================================
        // 🔎 TRACE WATCHLIST — Observer only (freeze-safe)
        // ============================================================
        public static readonly HashSet<string> TRACE_WATCH =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "steeering",
                "contol",
                "countrol",
                "tranceiver",
                "supllyterminal",
                "suplly",
                "swith",
                "sensterminal",
                "sens",
                "inteigent",
                "heaterignitiom",
                "ignitiom",
            };

        private static bool IsWatched(string norm)
        {
            return DEBUG_TRACE && TRACE_WATCH.Contains(norm);
        }

        private static void TraceWatch(string msg, string norm)
        {
            if (!IsWatched(norm)) return;
            TRACE.Add($"⭐ WATCH {msg}");
        }

        // ============================================================
        // 🔧 MASTER VOCABULARY VIEW — v12.5 Freeze Safe
        // ============================================================
        private static HashSet<string> MASTER_VOCAB =>
            new HashSet<string>(
                VOCABULARY["english"]
                    .Concat(VOCABULARY["technical"])
                    .Concat(VOCABULARY["abbrev"])
                    .Concat(VOCABULARY["whitelist"]),
                StringComparer.OrdinalIgnoreCase);

        private static HashSet<string> OPTION_CODES =>
           VOCABULARY.TryGetValue("option_codes", out var set)
               ? set
               : EMPTY_SET;

        private static readonly HashSet<string> EMPTY_SET =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly Regex TokenRe =
            new Regex(@"[A-Za-z0-9]+(?:[/_\-][A-Za-z0-9]+)*", RegexOptions.Compiled);

        private static readonly string[] LAYOUT_SIGNALS =
        {
            "left","right","front","rear",
            "up","down","ok","back",
            "forward","backward"
        };

        // ============================================================
        // 👁 VISUAL HIT MAP — Observer Only (Freeze Safe)
        // ============================================================
        public static readonly Dictionary<string, HashSet<int>> VISUAL_HITS =
            new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);

        private static HashSet<string> MASTER_VOCAB_CACHE =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static void RebuildMasterVocab()
        {
            MASTER_VOCAB_CACHE =
                new HashSet<string>(
                    VOCABULARY["english"]
                        .Concat(VOCABULARY["technical"])
                        .Concat(VOCABULARY["abbrev"])
                        .Concat(VOCABULARY["whitelist"]),
                    StringComparer.OrdinalIgnoreCase);
        }

        private static readonly string[] SCHEMA_SUFFIXES =
        {
            "terminal",
            "connector",
            "joint",
            "bus"
        };
        public static string NormalizeToken(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            var t = text.ToLowerInvariant().Trim();
            t = t.Replace("–", "-").Replace("—", "-");
            t = t.Replace("-", "").Replace("/", "").Replace(" ", "");

            // ------------------------------------------------------------
            // Schema suffix split (terminal / connector / joint / bus)
            // ------------------------------------------------------------
            foreach (var suf in SCHEMA_SUFFIXES)
            {
                if (t.EndsWith(suf) && t.Length > suf.Length + 2)
                {
                    var left = t.Substring(0, t.Length - suf.Length);
                    return left;
                }
            }

            return t;
        }
      
        private static string NormalizeCached(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            if (NORMALIZED_CACHE.TryGetValue(raw, out var cached))
                return cached;

            var norm = NormalizeToken(raw);
            NORMALIZED_CACHE[raw] = norm;
            return norm;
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
            RebuildMasterVocab();        // ⭐ GUARANTEED FRESH CACHE
            return set;
        }
        // 3/2/2026
        private static bool IsCompoundOfRealWords(string norm)
        {
            if (norm.Length < 6) return false;

            const int MIN_PART = 2;

            for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
            {
                var left = norm.Substring(0, i);
                var right = norm.Substring(i);

                bool leftReal = MASTER_VOCAB_CACHE.Contains(left);
                bool rightReal = MASTER_VOCAB_CACHE.Contains(right);

                if (leftReal && rightReal)
                    return true;
            }

            return false;
        }

        private static bool LooksLikeNumericSuffixIdentifier(string norm)
        {
            // relay1, motor2, sensor3, etc.
            if (norm.Length < 3) return false;

            int i = norm.Length - 1;

            // walk backward through digits
            while (i >= 0 && char.IsDigit(norm[i]))
                i--;

            if (i == norm.Length - 1)
                return false; // no digits at end

            var baseWord = norm.Substring(0, i + 1);

            return VOCABULARY["english"].Contains(baseWord)
                || VOCABULARY["technical"].Contains(baseWord);
        }
        private static void TraceBlock(string title, params (string key, string value)[] rows)
        {
            Trace(title);

            foreach (var (key, value) in rows)
            {
                Trace($"    {key.PadRight(6)}: {value}");
            }
        }
        private static void TraceFooter(string message)
        {
            Trace("");
            Trace("==================================================");
            Trace($"✔ {message.ToUpperInvariant()}");
            Trace("==================================================");
        }


        public class SpellcheckResult
        {
            public Dictionary<string, int> Miss { get; } =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, HashSet<int>> Pages { get; } =
                new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string> SurvivorReasons { get; } =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string> TokenDecisions { get; } =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string> CorrectionHints { get; } =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string> SemanticTelemetry { get; } =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, HashSet<int>> ZeroMatchPages { get; } =
                new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string> ZeroMatchRegion { get; } =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public HashSet<string> ManufacturerCandidates { get; } =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, int> ManufacturerCounts { get; } =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, int> ManufacturerBodyCounts
                = new(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, int> ManufacturerNamespaceHits
                = new(StringComparer.OrdinalIgnoreCase);
        }

        // ============================================================
        // 🧠 v12.5 AUTO-PROMOTION CONTRACT
        // ------------------------------------------------------------
        // • Runs AFTER semantic learning
        // • NEVER modifies detection logic
        // • ONLY promotes manufacturer identifiers
        // • Writes deterministically to dict_tech.txt
        // ============================================================

        // ============================================================
        // v12.5 FEATURE — AUTO MANUFACTURER PROMOTION
        // ------------------------------------------------------------
        // Freeze-safe learning layer.
        // Changing thresholds requires version bump.
        // ============================================================

        public static void AutoPromoteManufacturers(
            SpellcheckResult result,
            string dictTechPath,
            int minCount = 5)
        {
            if (!File.Exists(dictTechPath))
                return;

            if (!VOCABULARY.TryGetValue("technical", out var existing))
                return;

            // --------------------------------------------------
            // 🔎 PROMOTION DECISION TRACE — v12.5.2 Observer Only
            // --------------------------------------------------
            if (DEBUG_TRACE)
            {
                foreach (var kv in result.ManufacturerNamespaceHits
                    .OrderByDescending(kv => kv.Value))
                {
                    if (kv.Value >= MANUFACTURER_HIGH_CONFIDENCE_THRESHOLD)
                    {
                        Trace($"✔ PROMOTE_ALLOWED   {kv.Key.ToUpperInvariant(),-18} hits={kv.Value}");
                        TraceCSV("PROMOTION", "allowed", kv.Key, "namespace_high", $"hits={kv.Value}");
                    }
                    else
                    {
                        Trace($"⚠ PROMOTE_BLOCKED   {kv.Key.ToUpperInvariant(),-18} hits={kv.Value}");
                        TraceCSV("PROMOTION", "blocked", kv.Key, "namespace_low", $"hits={kv.Value}");
                    }
                }
            }

            var toPromote =
                result.ManufacturerNamespaceHits
                    .Where(kv => kv.Value >= MANUFACTURER_HIGH_CONFIDENCE_THRESHOLD)   // 🔒 HIGH confidence only
                    .Select(kv => kv.Key)
                    .Where(token => !existing.Contains(token))
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

            var promotedNow = new List<string>();

            if (toPromote.Count == 0)
                return;

            var fileLines = File.ReadAllLines(dictTechPath)
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var t in toPromote)
                fileLines.Add(t);

            File.WriteAllLines(dictTechPath, fileLines.OrderBy(x => x));

            Trace($"DICT_TECH canonicalized and sorted ({fileLines.Count} entries)");
            TraceCSV("DICT_TECH", "canonicalized", fileLines.Count.ToString(), "", "");

            foreach (var t in toPromote)
            {
                existing.Add(t);
                promotedNow.Add(t);

                // keep CSV telemetry (important for audits)
                TraceCSV("PROMOTE", "dict_tech", t, "", "");
            }

            if (promotedNow.Count > 0)
            {
                var joined = string.Join(", ", promotedNow.OrderBy(x => x));

                TraceBlock(
                    "🧊 DICT_TECH STABILIZED",
                    ("COUNT", promotedNow.Count.ToString()),
                    ("ITEMS", joined)
                );

                TraceCSV("DICT_TECH", "updated", promotedNow.Count.ToString(), "", $"[{joined}]");
            }
        }

        #region DETECTION STAGE
        // ============================================================
        // 🔒 SPELLCHECK PIPELINE SAFETY CONTRACT — v12.5+ Guarded Flow
        // ------------------------------------------------------------
        // This engine follows a strict staged architecture:
        //
        //   Detection  →  Semantic  →  Authority  →  Output
        //
        // CORE PRINCIPLES
        // ---------------
        // 1️⃣ Semantic classification MUST always execute before
        //    authority suppression or reviewer filtering.
        //    Semantic stage is observational and must remain side-effect safe.
        //
        // 2️⃣ RejectToken() is NOT authority logic.
        //    It may filter reviewer noise, but must never prevent
        //    structural or connector tokens from reaching semantic learning.
        //
        // 3️⃣ AuthorityLayer is the ONLY stage allowed to suppress tokens
        //    from reviewer output.
        //
        // 4️⃣ Detection stage must remain TRACE-safe:
        //      - Trace()
        //      - TraceCSV()
        //      - TraceWatch()
        //    must never be bypassed by early exits unless explicitly gated.
        //
        // 5️⃣ Structural tokens (connector_namespace, schema chains,
        //    layout chains, etc.) are allowed to bypass heuristic rejection
        //    so semantic telemetry and learning remain intact.
        //
        // WHEN MODIFYING THIS REGION:
        // ---------------------------
        // ✔ Prefer additive gates over reordering logic.
        // ✔ Avoid moving RejectToken above semantic classification.
        // ✔ Do not introduce new early 'continue' paths before semantic identity.
        //
        // VIOLATIONS OF THIS CONTRACT CAN BREAK:
        //   - learning telemetry
        //   - authority ladder stability
        //   - reviewer output determinism
        // ============================================================

        // ============================================================
        // 🔒 PIPELINE CONTRACT — DETECTION STAGE (v12.5+ GUARDED FLOW)
        // ------------------------------------------------------------
        // Execution Order:
        //   TOKENIZE → SEMANTIC → STRUCTURAL OVERRIDE → REJECT GATE → AUTHORITY
        //
        // Invariants:
        // • Semantic classification MUST execute before any rejection logic.
        // • RejectToken() is heuristic filtering, NOT authority.
        // • Structural / connector tokens must be observable by semantic learning.
        // • Detection stage must remain TRACE-safe (Trace / TraceCSV / TraceWatch).
        //
        // Rules for future changes:
        // ✔ Prefer additive gates over reordering.
        // ✔ Never introduce early 'continue' before semantic identity.
        // ✔ Numeric rejection must remain semantic-aware.
        // ============================================================

        // ============================================================
        // PIPELINE EXECUTION ORDER
        // ------------------------------------------------------------
        // 1️⃣ Token Detection Loop
        // 2️⃣ Semantic Classification (identity only)
        // 3️⃣ Structural Overrides
        // 4️⃣ Reject Gate (semantic-aware)
        // 5️⃣ Authority Layer (suppression decisions)
        // 6️⃣ Reporting / Output
        //
        // NOTE:
        // Region order in file is organizational only.
        // Actual phase order is controlled by function calls.
        // ============================================================

        public static SpellcheckResult SpellcheckTokensWithPages(
            List<(int page, string text)> pageTexts,
            HashSet<string> allowTerms,
            int minLen,
            Action<string>? progress = null)
        {
            EnsureCoreDictionariesLoaded();

            int connectorStartPage = FindConnectorStartPage(pageTexts);

            Trace($"CONNECTOR_START_PAGE={connectorStartPage}");

            ResetTrace();

            Trace($"MASTER_VOCAB_CACHE size={MASTER_VOCAB_CACHE.Count}");
            Trace($"DICT_HAS steering={VOCABULARY["english"].Contains("steering")}");
            Trace($"TECH_HAS steering={VOCABULARY["technical"].Contains("steering")}");
            Trace($"MASTER_HAS steering={MASTER_VOCAB_CACHE.Contains("steering")}");

            TRACE_TOTAL_TOKENS = 0;
            TRACE_REJECTED = 0;
            TRACE_EDIT_DISTANCE = 0;
            TRACE_AUTHORITY_SUPPRESSED = 0;

            Trace("==================================================");
            Trace("TRACE START — SpellcheckTokensWithPages");
            Trace($"minLen={minLen} allowTerms={allowTerms?.Count ?? 0} masterSize={MASTER_VOCAB_CACHE.Count}");
            Trace($"timestamp={DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            Trace("==================================================");

            var result = new SpellcheckResult();
            int total = pageTexts.Count;

            for (int i = 0; i < total; i++)
            {
                var (pageNo, text) = pageTexts[i];

                if (progress != null)
                {
                    int index = i;
                    if (index % 25 == 0 || index == 0 || index == total - 1)
                    {
                        progress($"🔍 Token pass page {pageNo}/{total}...");
                    }
                }

                foreach (Match m in TokenRe.Matches(text ?? string.Empty))
                {
                    var tok = m.Value;
                    TRACE_TOTAL_TOKENS++;

                    if (tok.Length < minLen) continue;

                    var t = BasicClean(tok);
                    var norm = NormalizeCached(tok);

                    var reason = "";

                    // --------------------------------------------------
                    // WORD + TYPO GLUE DETECTION (e.g., heaterignitiom)
                    // --------------------------------------------------

                    //if (norm.Length >= 10)
                    //{
                       // var typoSegment = DetectWordPlusTypo(norm);
                       // if (typoSegment != null)
                        //{
                           // Trace($"WORD_TYPO_SPLIT '{norm}' -> '{typoSegment}'");

                           // norm = typoSegment;
                            //reason = "edit_distance_typo";
                            //TRACE_EDIT_DISTANCE++;
                        //}
                   // }

                    // ============================================================
                    // 🧠 MASTER VOCABULARY AUTHORITY (freeze-safe)
                    // ============================================================

                    if (VOCABULARY["english"].Contains(norm) ||
                        allowTerms.Contains(norm) ||
                        VOCABULARY["technical"].Contains(norm) ||
                        VOCABULARY["abbrev"].Contains(norm) ||
                        VOCABULARY["whitelist"].Contains(norm))
                    {
                        TraceWatch(
                            $"MASTER_SKIP (treated as vocab) EN={VOCABULARY["english"].Contains(norm)} " +
                            $"TECH={VOCABULARY["technical"].Contains(norm)} " +
                            $"ABBR={VOCABULARY["abbrev"].Contains(norm)} " +
                            $"WHITE={VOCABULARY["whitelist"].Contains(norm)} " +
                            $"DICT_PARAM={VOCABULARY["english"].Contains(norm)}",
                            norm);

                        string lexClass =
                            VOCABULARY["whitelist"].Contains(norm) ? "whitelist_word" :
                            VOCABULARY["technical"].Contains(norm) ? "technical_word" :
                            VOCABULARY["abbrev"].Contains(norm) ? "abbrev_word" :
                            allowTerms.Contains(norm) ? "schema_identifier" :
                            "english_word";

                        result.SemanticTelemetry[norm] = lexClass;

                        TraceCSV("MASTER", lexClass, norm, "vocab_hit");
                        continue;
                    }

                    Trace($"ALLOW_CHECK norm='{norm}' contains={allowTerms.Contains(norm)}");

                    var tokenCtx = new TokenContext(tok, norm, pageNo);
                    var semanticClass = ClassifyTokenSemantic(tokenCtx);
                    // ------------------------------------------------------------
                    // 🛑 LEXICAL SAFETY OVERRIDE
                    // If token is pure alphabetic and not in MASTER,
                    // do NOT allow structural or compound semantic classes
                    // to override lexical analysis.
                    // ------------------------------------------------------------
                    if (!MASTER_VOCAB_CACHE.Contains(norm)
                        && norm.All(char.IsLetter))
                    {
                        if (semanticClass == "connector_schema_chain"
                            || semanticClass == "compound_glue"
                            || semanticClass == "structural_layout_chain")
                        {
                            semanticClass = "unknown_semantic";
                        }
                    }
                    Trace($"SEMANTIC norm='{norm}' class='{semanticClass}'");

                    // ============================================================
                    // 🧠 SIMPLE PLURAL ACCEPTANCE (v12.5.2)
                    // Must run AFTER master vocab check
                    // Must run BEFORE edit-distance logic
                    // ============================================================

                    if (norm.EndsWith("s") && norm.Length > 3)
                    {
                        var singular = norm.Substring(0, norm.Length - 1);

                        if (VOCABULARY["english"].Contains(singular) ||
                            VOCABULARY["technical"].Contains(singular) ||
                            VOCABULARY["whitelist"].Contains(singular) ||
                            VOCABULARY["abbrev"].Contains(singular))
                        {
                            result.SemanticTelemetry[norm] = "plural_vocab_match";
                            TraceCSV("MASTER", "plural_word", norm, "plural_match");
                            continue;
                        }
                    }


                    // ------------------------------------------------------------
                    // 🧭 STRUCTURAL OVERRIDES (v12.5 SAFE)
                    // Semantic labels ONLY — no early exits
                    // ------------------------------------------------------------
                    if (IsFullyStructuralChain(norm))
                    {
                        semanticClass = "structural_layout_chain";
                    }
                    else if (LooksLikeNumericSuffixIdentifier(norm))
                    {
                        semanticClass = "numeric_suffix_identifier";
                    }

                    // 🔒 FINAL LEXICAL SAFETY GUARD
                    if (!MASTER_VOCAB_CACHE.Contains(norm)
                        && norm.All(char.IsLetter)
                        && semanticClass != null
                        && semanticClass.StartsWith("connector_schema_", StringComparison.Ordinal))
                    {
                        semanticClass = "unknown_semantic";
                    }



                    TraceWatch($"SEEN raw='{tok}'", norm);
                    TraceWatch($"TOK raw='{tok}' norm='{norm}' page={pageNo}", norm);
                    TraceCSV("SEEN", "raw", tok, $"norm={norm}");
                    TraceCSV("TOK", "norm", norm, "", $"page={pageNo}");
                    TraceCSV("NORMALIZE", "map", tok, "", $"→{norm}");

                    // 🔒 Protect real lexical candidates from structural hijack
                    if (!MASTER_VOCAB_CACHE.Contains(norm)
                        && norm.All(char.IsLetter))
                    {
                        if (semanticClass != null &&
                            semanticClass.StartsWith("connector_schema_", StringComparison.Ordinal))
                        {
                            semanticClass = "unknown_semantic";
                        }
                    }

                    // ------------------------------------------------------------
                    // 🧠 SEMANTIC-AWARE REJECT GATE (v12.5 LEARNING SAFE)
                    // ------------------------------------------------------------
                    bool allowStructuralBypass =
                           semanticClass == "connector_namespace"
                        || semanticClass == "connector_schema_connector"
                        || semanticClass == "connector_schema_terminal"
                        || semanticClass == "connector_schema_joint"
                        || semanticClass == "connector_manufacturer_prefix"
                        || semanticClass == "structural_layout_chain"
                        || semanticClass == "numeric_suffix_identifier";

                    // ------------------------------------------------------------
                    // 🏷 OPTION CODE AUTHORITY (standalone suppression only)
                    // ------------------------------------------------------------
                    if (OPTION_CODES.Contains(norm))
                    {
                        result.SemanticTelemetry[norm] = "option_code";
                        result.TokenDecisions[t] = "option_code";
                        continue;
                    }
                    TraceWatch($"REJECT_CHECK allowStructuralBypass={allowStructuralBypass}", norm);
                    if (!allowStructuralBypass && RejectToken(norm))
                    {
                        TRACE_REJECTED++;
                        Trace($"CHECK RejectToken('{tok}')");
                        result.TokenDecisions[t] = "rejected_by_heuristic";
                        Trace($"REJECTED_BY_HEURISTIC norm='{norm}' raw='{tok}'");
                        TraceWatch("REJECTED_BY_HEURISTIC", norm);
                        continue;
                    }

                    // ------------------------------------------------------------
                    // 🧭 FULL LEXICAL IDENTITY ASSIGNMENT (v12.5+ SAFE)
                    // Guarantees every token receives a semantic class
                    // ------------------------------------------------------------
                    if (semanticClass == null)
                    {
                        if (allowTerms.Contains(norm))
                            semanticClass = "schema_identifier";
                        else if (VOCABULARY["abbrev"].Contains(norm))
                            semanticClass = "abbrev_word";
                        else if (VOCABULARY["technical"].Contains(norm))
                            semanticClass = "technical_word";
                        else if (VOCABULARY["english"].Contains(norm))
                            semanticClass = "english_word";
                        else if (VOCABULARY["whitelist"].Contains(norm))
                            semanticClass = "whitelist_word";
                        else
                            semanticClass = "unknown_semantic";
                    }

                    // Always record telemetry (authoritative)
                    if (!result.SemanticTelemetry.ContainsKey(norm))
                        result.SemanticTelemetry[norm] = semanticClass;

                    // ------------------------------------------------------------
                    // ⭐ CONNECTOR MANUFACTURER LEARNING TELEMETRY
                    // Freeze-safe: telemetry only, no authority impact
                    // ------------------------------------------------------------
                    if (semanticClass == "connector_manufacturer")
                    {
                        result.SemanticTelemetry[norm] = "manufacturer_candidate";
                    }

                    TraceCSV("SEMANTIC", "norm", norm, semanticClass, "");

                    // ------------------------------------------------------------
                    // 🔌 LEARNING TELEMETRY — Manufacturer Auto Discovery
                    // Safe: Debug/learning only, no authority impactif (semanticClass == "connector_namespace")
                    // ------------------------------------------------------------
                    if (semanticClass == "connector_namespace")
                    {
                        if (norm.StartsWith("type") && norm.Length > 4)
                        {
                            var suffixRaw = norm.Substring(4);

                            // 🧠 Extract manufacturer letters only
                            var suffix = new string(
                                suffixRaw.TakeWhile(char.IsLetter).ToArray()
                            );

                            string[] schemaWords = { "connector", "terminal", "joint", "bus" };

                            if (suffix.Length >= 3 &&
                                !schemaWords.Contains(suffix))
                            {
                                result.ManufacturerCandidates.Add(suffix);

                                Trace($"LEARN manufacturer_candidate='{suffix}' from='{norm}'");
                                TraceCSV("LEARN", "manufacturer", suffix, "", $"source={norm}");
                            }
                        }
                    }

                    // ============================================================
                    // 🧠 AUTO-MANUFACTURER LEARNING — v12.5 SAFE
                    // ------------------------------------------------------------
                    // Freeze-safe telemetry only
                    // Does NOT affect authority or suppression
                    // ============================================================
                    if (semanticClass == "connector_namespace" ||
                        semanticClass == "connector_manufacturer" ||
                        semanticClass == "connector_manufacturer_prefix")
                    {
                        string candidate = norm;

                        // --------------------------------------------------------
                        // Strip known schema prefixes
                        // --------------------------------------------------------
                        if (candidate.StartsWith("type"))
                            candidate = candidate.Substring(4);

                        if (candidate.StartsWith("name"))
                            candidate = candidate.Substring(4);

                        // --------------------------------------------------------
                        // Extract ONLY leading letters
                        // Example:
                        //   rosenberger59z117 → rosenberger
                        // --------------------------------------------------------
                        var lettersOnly = new string(candidate
                            .TakeWhile(char.IsLetter)
                            .ToArray());

                        // --------------------------------------------------------
                        // Ignore short or schema words
                        // --------------------------------------------------------
                        string[] schemaWords =
                        {
                            "connector",
                            "terminal",
                            "joint",
                            "bus",
                            "type",
                            "name"
                        };

                        if (lettersOnly.Length >= 5 &&
                            !schemaWords.Contains(lettersOnly))
                        {
                            if (!result.ManufacturerCounts.ContainsKey(lettersOnly))
                                result.ManufacturerCounts[lettersOnly] = 0;

                            result.ManufacturerCounts[lettersOnly]++;

                            // ⭐ Namespace-confirmed telemetry
                            if (semanticClass == "connector_namespace")
                            {
                                if (!result.ManufacturerNamespaceHits.ContainsKey(lettersOnly))
                                    result.ManufacturerNamespaceHits[lettersOnly] = 0;

                                result.ManufacturerNamespaceHits[lettersOnly]++;
                            }

                            // ⭐ BODY REGION CONFIDENCE BOOST (v12.5 SAFE)
                            string region = pageNo >= connectorStartPage ? "connector" : "body";

                            if (region == "body")
                            {
                                if (!result.ManufacturerBodyCounts.ContainsKey(lettersOnly))
                                    result.ManufacturerBodyCounts[lettersOnly] = 0;

                                result.ManufacturerBodyCounts[lettersOnly]++;
                            }

                            Trace($"LEARN manufacturer_candidate='{lettersOnly}' from='{norm}' region='{region}'");
                            TraceCSV("LEARN", "manufacturer", lettersOnly, region, $"source={norm}");
                        }
                    }

                    // ------------------------------------------------------------
                    // 🧪 Manufacturer learning telemetry (freeze-safe)
                    // ------------------------------------------------------------
                    if (semanticClass == "connector_manufacturer_prefix")
                    {
                        result.SemanticTelemetry[norm] = "manufacturer_candidate";
                    }

                    if (allowTerms.Contains(t) || allowTerms.Contains(norm))
                    {
                        result.SurvivorReasons[norm] = ApplyAuthorityLayer(norm, "allow_listed", semanticClass);
                        result.TokenDecisions[t] = "allow_listed";
                        continue;
                    }

                    if (VOCABULARY["english"].Contains(norm))
                    {
                        result.TokenDecisions[t] = "master_vocab_word";
                        continue;
                    }

                    if (IsWatched(norm))
                    {
                        Trace($"WATCH_DICT_CHECK norm='{norm}' " +
                              $"EN={VOCABULARY["english"].Contains(norm)} " +
                              $"TECH={VOCABULARY["technical"].Contains(norm)} " +
                              $"DICT_PARAM={VOCABULARY["english"].Contains(norm)}" +
                              $"MASTER={MASTER_VOCAB_CACHE.Contains(norm)}");
                    }

                    // ------------------------------------------------------------
                    // 🔌 SINGLE-LETTER SCHEMA PREFIX GLUE
                    // ------------------------------------------------------------
                    if (norm.Length > 8
                        && norm.All(char.IsLetter))
                    {
                        string suffix = norm.Substring(1);

                        if (MASTER_VOCAB_CACHE.Contains(suffix)
                            && (suffix == "terminal" || suffix == "connector"))
                        {
                            semanticClass = "connector_schema_prefix_glue";
                            continue; // skip edit-distance entirely
                        }
                    }

                    // --------------------------------------------------
                    // OCR garbage guard
                    // --------------------------------------------------
                    if (LooksLikeOcrGarbage(norm))
                    {
                        Trace($"OCR_SUPPRESS '{norm}'");
                        result.TokenDecisions[t] = "OCR_Garbage";
                        continue;
                    }

                    string? match = null;

                    // ------------------------------------------------------------
                    // 🧠 EDIT DISTANCE GATING — v12.5.2 CLEAN
                    // ------------------------------------------------------------

                    bool isStructural =
                              semanticClass == "structural_layout_chain"
                           || semanticClass == "layout_matrix_glue"
                           || semanticClass == "numeric_suffix_identifier"
                           || semanticClass == "connector_namespace"
                           || semanticClass == "connector_layout_glue";

                    // Abbrev guard
                    bool isKnownAbbrev = VOCABULARY["abbrev"].Contains(norm);
                    bool isShortAllLetters = norm.Length <= 3 && norm.All(char.IsLetter);

                    // ------------------------------------------------------------
                    // 🧠 SIMPLE MORPHOLOGY GUARD (Plural Support)
                    // ------------------------------------------------------------

                    // HARD MASTER VOCAB GUARD
                    // Never run edit-distance on known valid words
                    if (!MASTER_VOCAB_CACHE.Contains(norm)
                        && semanticClass != "compound_glue")
                    {
                        // If plural form matches singular in dictionary, skip edit-distance
                        if (norm.EndsWith("s") && norm.Length > 3)
                        {
                            var singular = norm.Substring(0, norm.Length - 1);

                            if (!MASTER_VOCAB_CACHE.Contains(singular)
                                && !isStructural
                                && !isKnownAbbrev
                                && !isShortAllLetters)
                            {
                                Trace($"EDIT_CHECK token='{norm}'");
                                match = FindEditDistanceOneMatch(norm, MASTER_VOCAB_CACHE);
                            }
                        }
                        else if (!isStructural
                            && !isKnownAbbrev
                            && !isShortAllLetters)
                        {
                            Trace($"EDIT_CHECK token='{norm}'");
                            match = FindEditDistanceOneMatch(norm, MASTER_VOCAB_CACHE);
                        }
                    }

                    if (match != null)
                    {
                        Console.WriteLine($"EDIT_MATCH {norm} -> {match}");
                        Trace($"EDIT_MATCH token='{norm}' matched='{match}'");
                        var classificationReason = ClassifyEditDistanceToken(norm);

                        if (classificationReason == "tier0_identifier")
                        {
                            Trace($"TIER0_STABILIZE identifier='{norm}'");
                            semanticClass = "tier0_identifier";
                        }

                        TRACE_EDIT_DISTANCE++;
                        result.CorrectionHints[norm] = match;

                        var authorityReason =
                            ApplyAuthorityLayer(norm, classificationReason, semanticClass);

                        result.SurvivorReasons[norm] = authorityReason;

                        if (!string.IsNullOrWhiteSpace(authorityReason))
                        {
                            if (!result.Miss.ContainsKey(norm))
                                result.Miss[norm] = 0;

                            result.Miss[norm] += 1;

                            if (!result.Pages.ContainsKey(norm))
                                result.Pages[norm] = new HashSet<int>();

                            result.Pages[norm].Add(pageNo);
                            if (!VISUAL_HITS.TryGetValue(norm, out var set))
                            {
                                set = new HashSet<int>();
                                VISUAL_HITS[norm] = set;
                            }
                            set.Add(pageNo);
                        }
                        if (IsWatched(norm))
                        {
                            Trace($"WATCH_EDIT_MATCH norm='{norm}' match='{match ?? "NULL"}'");
                        }
                        result.TokenDecisions[t] = $"{classificationReason}->{match}";
                        continue;
                    }

                    Trace($"TOK raw='{tok}' norm='{norm}' page={pageNo}");

                    // --------------------------------------------------
                    // OCR garbage suppression
                    // --------------------------------------------------
                    if (LooksLikeOcrGarbage(norm))
                    {
                        TRACE_AUTHORITY_SUPPRESSED++;
                        result.TokenDecisions[t] = "OCR_Garbage";
                        continue;
                    }

                    if (IsAlpha(norm) && norm.Length >= minLen)
                    {
                        var authorityReason =
                            ApplyAuthorityLayer(norm, "unrecognized_word", semanticClass);

                        if (string.IsNullOrWhiteSpace(authorityReason))
                        {
                            TRACE_AUTHORITY_SUPPRESSED++;
                            result.TokenDecisions[t] = "suppressed_by_authority";
                            Trace($"AUTHORITY norm='{norm}' reason='unrecognized_word' -> '{authorityReason ?? "SUPPRESSED"}'");
                            TraceWatch($"AUTHORITY result='{authorityReason ?? "SUPPRESSED"}'", norm);
                            continue;
                        }

                        if (!result.ZeroMatchPages.ContainsKey(norm))
                            result.ZeroMatchPages[norm] = new HashSet<int>();

                        result.ZeroMatchPages[norm].Add(pageNo);

                        string region = pageNo >= connectorStartPage ? "connector" : "body";

                        if (!result.ZeroMatchRegion.ContainsKey(norm))
                            result.ZeroMatchRegion[norm] = region;

                        if (!result.Miss.ContainsKey(norm))
                            result.Miss[norm] = 0;

                        result.Miss[norm] += 1;

                        if (!result.Pages.ContainsKey(norm))
                            result.Pages[norm] = new HashSet<int>();

                        result.Pages[norm].Add(pageNo);
                        if (!VISUAL_HITS.TryGetValue(norm, out var set))
                        {
                            set = new HashSet<int>();
                            VISUAL_HITS[norm] = set;
                        }
                        set.Add(pageNo);

                        result.SurvivorReasons[norm] = authorityReason;
                        result.TokenDecisions[t] = "unrecognized_word";
                    }

                    Trace($"SEMANTIC norm='{norm}' class='{semanticClass ?? "null"}'");
                }
            }
            WriteLearningSummary(result);
            SpellcheckPdfV124.AuditEnglishDictionaryFragments(
                       OutputPathResolver.Resolve("dict_en_fragment_audit.txt"));
            return result;
        }

        #endregion DETECTION STAGE

        #region AUTHORITY STAGE

        private static readonly HashSet<string> NISSAN_STRUCTURAL_PARTS =
            new(StringComparer.OrdinalIgnoreCase)
        {
            // sides
            "rh","lh",

            // control modules
            "bcm","ecm","ipdm","cpu","adas","can","afs",

            // common WD words
            "door","battery","front","rear","actuator","sensor","switch","lamp","motor"
        };

        // ============================================================
        // 🧩 AUTHORITY HELPER — Safe Compound (english/tech/abbrev)
        // Freeze-safe: authority decision only
        // Purpose: Suppress glued compounds like "rhdoor", "lhheadlamp", "jbground"
        // ============================================================

        private static readonly HashSet<string> STOPWORD_GLUE =
            new(StringComparer.OrdinalIgnoreCase)
        {
            "on", "to", "with", "from", "for", "and", "of"
        };

        //private static bool IsSafePart(
        //    string part,
        //    HashSet<string> dictEn,
        //    HashSet<string> dictTech,
        //    HashSet<string> dictAbbrev)
        //{
        //    if (string.IsNullOrWhiteSpace(part)) return false;
        //    if (part.Length == 1) return false; // avoids "a"+"terminal" type glue
        //    if (STOPWORD_GLUE.Contains(part))
        //        return true;

        //    return dictAbbrev.Contains(part) || dictTech.Contains(part) || dictEn.Contains(part);
        //}

        //private static bool LooksLikeSafeCompoundAuthority(
        //    string norm,
        //    HashSet<string> dictEn,
        //    HashSet<string> dictTech,
        //    HashSet<string> dictAbbrev,
        //    out string reason)
        //{
        //    reason = "";

        //    if (norm.Length < 6) return false;

        //    const int MIN_PART = 2;

        //    for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
        //    {
        //        var left = norm.Substring(0, i);
        //        var right = norm.Substring(i);

        //        bool leftReal =
        //            dictTech.Contains(left)
        //            || (dictEn.Contains(left) && !IsBlockedCompoundFragment(left));

        //        bool rightReal =
        //               dictTech.Contains(right)
        //            || (dictEn.Contains(right) && !IsBlockedCompoundFragment(right));

        //        bool leftAbbrev = dictAbbrev.Contains(left);
        //        bool rightAbbrev = dictAbbrev.Contains(right);

        //        bool leftStop = STOPWORD_GLUE.Contains(left);
        //        bool rightStop = STOPWORD_GLUE.Contains(right);

        //        // ----------------------------------------------------
        //        // abbrev + real
        //        // ----------------------------------------------------
        //        if (leftAbbrev && rightReal)
        //        {
        //            reason = "safe_compound_abbrev_real";
        //            return true;
        //        }

        //        // ----------------------------------------------------
        //        // real + abbrev
        //        // ----------------------------------------------------
        //        if (leftReal && rightAbbrev)
        //        {
        //            reason = "safe_compound_real_abbrev";
        //            return true;
        //        }

        //        // ----------------------------------------------------
        //        // abbrev + stopword  (rhto)
        //        // ----------------------------------------------------
        //        if (leftAbbrev && rightStop)
        //        {
        //            reason = "safe_compound_abbrev_stopword";
        //            return true;
        //        }

        //        // ----------------------------------------------------
        //        // real + real
        //        // ----------------------------------------------------
        //        if (leftReal && rightReal)
        //        {
        //            reason = "safe_compound_dictionary_dictionary";
        //            return true;
        //        }
        //    }

        //    return false;
        //}

        // ============================================================
        // 🔎 Fragment Guard (Authority layer only)
        // Blocks short dictionary stems from enabling safe compounds
        // ============================================================
        private static bool IsBlockedCompoundFragment(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return true;

            // Only care about very short alphabetic fragments
            if (s.Length > 4) return false;
            if (!s.All(char.IsLetter)) return false;

            // Known high-risk stems
            return s is
                "a" or "an" or "in" or "on" or "to" or "of" or "for" or "from" or "with"
                or "con" or "cont" or "com" or "co"
                or "sen" or "sens"
                or "tol";
        }

        private static readonly HashSet<string> STRUCTURAL_UNITS =
             new(StringComparer.OrdinalIgnoreCase)
        {
            "up","down","front","back","left","right","rear",
            "to","on","of","with","from","for","and",
            "bus","terminal","connector","joint"
        };

        private static bool IsFullyStructuralChain(string norm)
        {
            if (norm.Length < 6) return false;

            int i = 0;

            while (i < norm.Length)
            {
                bool matched = false;

                // try longest units first
                foreach (var unit in STRUCTURAL_UNITS.OrderByDescending(u => u.Length))
                {
                    if (i + unit.Length <= norm.Length &&
                        norm.Substring(i, unit.Length).Equals(unit, StringComparison.OrdinalIgnoreCase))
                    {
                        i += unit.Length;
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                    return false;
            }

            return true;
        }

        private static string? DetectWordPlusTypo(string norm)
        {
            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];

            if (dict.Contains(norm) || tech.Contains(norm))
                return null;

            for (int i = 3; i < norm.Length - 3; i++)
            {
                var left = norm.Substring(0, i);
                var right = norm.Substring(i);

                bool leftWord = dict.Contains(left) || tech.Contains(left);
                bool rightWord = dict.Contains(right) || tech.Contains(right);

                // safe compound
                if (leftWord && rightWord)
                    return null;

                // word + typo
                if (leftWord && !rightWord)
                {
                    var match = FindEditDistanceOneMatch(right, MASTER_VOCAB_CACHE);
                    if (match != null)
                        return right;
                }

                // typo + word
                if (!leftWord && rightWord)
                {
                    var match = FindEditDistanceOneMatch(left, MASTER_VOCAB_CACHE);
                    if (match != null)
                        return left;
                }
            }

            return null;
        }

        private static bool IsPrefixNoise(string norm)
        {
            if (norm.Length < 5)
                return false;

            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];

            // --------------------------------------------------
            // 1️⃣ existing prefix test
            // --------------------------------------------------
            for (int i = 1; i <= 2; i++)
            {
                if (norm.Length <= i) break;

                var right = norm.Substring(i);

                if (dict.Contains(right) || tech.Contains(right))
                    Trace($"SECOND_PASS_NOISE norm='{norm}'"); 
                return true;
            }

            // --------------------------------------------------
            // 2️⃣ repeated chunk pattern (OCR echo)
            // examples: ecec, ucucuc, rorovgvg
            // --------------------------------------------------
            if (norm.Length >= 4)
            {
                int half = norm.Length / 2;

                if (norm.Substring(0, half) == norm.Substring(half))
                    Trace($"SECOND_PASS_NOISE norm='{norm}'"); 
                return true;
            }

            // --------------------------------------------------
            // 3️⃣ very low vowel density (OCR garbage)
            // examples: vkvd, swsw, hrst, ucucucxx
            // --------------------------------------------------
            int vowels = norm.Count(c => "aeiou".Contains(char.ToLowerInvariant(c)));

            if (norm.Length >= 5 && vowels <= 1)
                Trace($"SECOND_PASS_NOISE norm='{norm}'"); 
            return true;

            // --------------------------------------------------
            // 4️⃣ repeated 2-character pattern (swsw, ecec)
            // --------------------------------------------------
            if (norm.Length == 4)
            {
                if (norm.Substring(0, 2) == norm.Substring(2, 2))
                    Trace($"SECOND_PASS_NOISE norm='{norm}'"); 
                return true;
            }
            return false;
        }

        //private static bool LooksLikeGluedDictionaryWord(string norm)
        //{
        //    if (norm.Length < 6) return false;

        //    const int MIN_PART = 2;

        //    var dict = VOCABULARY["english"];
        //    var tech = VOCABULARY["technical"];
        //    var abbr = VOCABULARY["abbrev"];

        //    for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
        //    {
        //        var left = norm.Substring(0, i);
        //        var right = norm.Substring(i);

        //        // 🔒 Strict: abbrev must be meaningful length
        //        bool leftAbbrev = abbr.Contains(left) && left.Length >= 3;
        //        bool rightReal = dict.Contains(right) || tech.Contains(right);

        //        if (leftAbbrev && rightReal)
        //        {
        //            if (IsWatched(norm))
        //                Trace($"GLUED_FIRE norm='{norm}' left='{left}' right='{right}' leftAbbrev={leftAbbrev} rightReal={rightReal}");

        //            Trace($"GLUED_SUPPRESS norm='{norm}' split='{left}+{right}'");
        //            return true;
        //        }
        //    }

        //    return false;
        //}
        //private static bool LooksLikeStopwordGlue(string norm)
        //{
        //    var dict = VOCABULARY["english"];
        //    var tech = VOCABULARY["technical"];

        //    const int MIN_LEFT = 2;

        //    for (int i = MIN_LEFT; i < norm.Length; i++)
        //    {
        //        var left = norm.Substring(0, i);
        //        var right = norm.Substring(i);

        //        bool leftReal = dict.Contains(left) || tech.Contains(left);
        //        bool rightReal = dict.Contains(right) || tech.Contains(right);

        //        bool leftStop = STOPWORD_GLUE.Contains(left);
        //        bool rightStop = STOPWORD_GLUE.Contains(right);

        //        // REAL + STOPWORD
        //        if (leftReal && rightStop)
        //        {
        //            Trace($"STOPWORD_GLUE norm='{norm}' split='{left}+{right}'");
        //            TraceCSV("AUTHORITY", "suppress", norm, "unrecognized_word", "stopword_glue");
        //            return true;
        //        }

        //        // STOPWORD + REAL   ⭐ THIS IS WHAT YOUR DATA NEEDS
        //        if (leftStop && rightReal)
        //        {
        //            Trace($"STOPWORD_GLUE norm='{norm}' split='{left}+{right}'");
        //            TraceCSV("AUTHORITY", "suppress", norm, "unrecognized_word", "stopword_glue");
        //            return true;
        //        }

        //    }

        //    return false;
        //}

        //private static bool LooksLikeStopwordCompound(string norm)
        //{
        //    var dict = VOCABULARY["english"];
        //    var tech = VOCABULARY["technical"];
        //    var white = VOCABULARY["whitelist"];

        //    // ⭐ Handle REALWORD + STOPWORD (suffix)
        //    foreach (var stop in STOPWORD_GLUE)
        //    {
        //        if (norm.EndsWith(stop) && norm.Length > stop.Length + 2)
        //        {
        //            var left = norm.Substring(0, norm.Length - stop.Length);

        //            bool leftReal =
        //                VOCABULARY["english"].Contains(left) ||
        //                VOCABULARY["technical"].Contains(left) ||
        //                VOCABULARY["whitelist"].Contains(left);

        //            if (leftReal)
        //            {
        //                Trace($"STOPWORD_SUFFIX norm='{norm}' split='{left}+{stop}'");
        //                return true;
        //            }
        //        }
        //    }

        //    foreach (var stop in STOPWORD_GLUE)
        //    {
        //        int idx = norm.IndexOf(stop, StringComparison.Ordinal);
        //        if (idx < 2) continue;

        //        int rightLen = norm.Length - (idx + stop.Length);
        //        if (rightLen < 2) continue;

        //        var left = norm.Substring(0, idx);
        //        var right = norm.Substring(idx + stop.Length);

        //        bool leftReal = dict.Contains(left) || tech.Contains(left) || white.Contains(left);
        //        bool rightReal = dict.Contains(right) || tech.Contains(right) || white.Contains(right);

        //        if (leftReal && rightReal)
        //        {
        //            Trace($"STOPWORD_COMPOUND norm='{norm}' split='{left}+{stop}+{right}'");
        //            return true;
        //        }
        //    }

        //    return false;
        //}
        private static bool LooksLikeNissanStructuralToken(string norm)
        {
            if (norm.Length < 6) return false;

            int hits = 0;

            foreach (var part in NISSAN_STRUCTURAL_PARTS)
            {
                if (norm.Contains(part))
                    hits++;
            }

            // require multiple structural signals
            return hits >= 2;
        }

        // ============================================================
        // ✅ SAFE COMPOUND CHAIN (Authority-only)
        // Allows multi-part chains using:
        //   - vocab words (english/technical/whitelist)
        //   - structural units (up/down/to/etc.)
        //   - Nissan structural parts (bcm/ecm/can/etc.)
        // Freeze-safe: authority only
        // ============================================================
        private static bool LooksLikeSafeCompoundChain(string norm)
        {
            if (norm.Length < 6) return false;

            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];
            var white = VOCABULARY["whitelist"];
            var abbrev = VOCABULARY["abbrev"];   // ✅ ADD

            bool IsUnit(string s) =>
                STRUCTURAL_UNITS.Contains(s) || NISSAN_STRUCTURAL_PARTS.Contains(s);

            bool IsVocab(string s)
            {
                if (tech.Contains(s) || white.Contains(s) || abbrev.Contains(s))
                    return true;

                if (dict.Contains(s) && !IsBlockedCompoundFragment(s))
                    return true;

                return false;
            }

            var memo = new Dictionary<int, bool>();

            bool CanSplitFrom(int idx, int parts)
            {
                if (idx == norm.Length) return parts >= 2;
                if (memo.TryGetValue(idx, out var cached)) return cached;

                for (int len = 2; idx + len <= norm.Length; len++)
                {
                    var seg = norm.Substring(idx, len);

                    if (IsVocab(seg) || IsUnit(seg))
                    {
                        if (CanSplitFrom(idx + len, parts + 1))
                            return memo[idx] = true;
                    }
                }

                return memo[idx] = false;
            }

            return CanSplitFrom(0, 0);
        }

        private static string? ApplyAuthorityLayer(
            string norm,
            string reason,
            string? semanticClass,
            string? authorityHint = null)

        {
            Trace($"AUTH_DEBUG semanticClass='{semanticClass}' token='{norm}'");
            // Absolute vocabulary authority
            if (reason == "dictionary_word") return null;
            if (reason == "allow_listed") return null;

            // --------------------------------------------------
            // 🟦 Tier0 identifiers are NEVER reviewer-facing
            // --------------------------------------------------
            if (!string.IsNullOrEmpty(semanticClass) &&
                semanticClass.Contains("tier0_identifier"))
            {
                AUTH_TIER0_BYPASS++;
                Trace($"✅ TIER0_BYPASS FIRED norm='{norm}' semantic='{semanticClass}'");
                Trace($"AUTHORITY_BYPASS tier0_identifier='{norm}'");
                return null; // suppress
            }



            // ============================================================
            // 🧊 v12.5.1 PRECEDENCE GUARANTEE
            // ------------------------------------------------------------
            // Edit-distance typos MUST NEVER be suppressed by structural
            // or compound logic.
            //
            // If IsEditDistance == true:
            //     Structural suppression block is bypassed.
            //     Token survives unless explicitly authority-locked.
            //
            // This contract preserves lexical correctness over
            // structural inference.
            // ============================================================
            // 🧠 SEMANTIC STRUCTURAL SUPPRESSION
            // Only suppress semantic-structural noise for UNRECOGNIZED words.
            // Do NOT suppress edit-distance typos (real misspellings can be mis-labeled).
            // --------------------------------------------------

            bool IsEditDistance =
                reason == "edit_distance_typo" ||
                reason == "probable_typo";

            // ============================================================
            // 🧊 EDIT-DISTANCE PRECEDENCE (HARD GUARANTEE)
            // Authority MUST NOT suppress real misspellings,
            // even if they look structural or compound.
            // ============================================================
            if (IsEditDistance)
            {
                return reason;
            }

            string[] schemaPrefixes = { "name", "wire", "line", "unit", "harness", "signal", "joint" };

            foreach (var prefix in schemaPrefixes)
            {
                if (norm.StartsWith(prefix) &&
                    norm.Length > prefix.Length &&
                    norm.Length <= prefix.Length + 6)
                {
                    AUTH_SCHEMA_GLUE++;
                    return null;
                }
            }

            // --------------------------------------------------
            // REAL WORD COMPOUND SUPPRESSION
            // --------------------------------------------------

            if (IsCompoundOfRealWords(norm))
            {
                AUTH_SAFE_COMPOUND++;
                return null;
            }

            if (Regex.IsMatch(norm, @"^harness\d+[a-z]$"))
            {
                AUTH_STRUCTURAL_SUPPRESS++;
                return null;
            }

            // --------------------------------------------------
            // ✅ SAFE COMPOUND CHAIN (Authority owns this)
            // --------------------------------------------------
            if (LooksLikeSafeCompoundChain(norm))
            {
                AUTH_SAFE_COMPOUND++;
                Trace($"AUTHORITY_SUPPRESS safe_compound_chain='{norm}'");
                TraceCSV("AUTHORITY", "suppress", norm, "safe_compound_chain");
                return null;
            }

            if (semanticClass == "OCR_Garbage")
            {
                Trace($"AUTHORITY_SUPPRESS OCR_Garbage='{norm}'");
                TraceCSV("AUTHORITY", "suppress", norm, "OCR_Garbage");
                return null;
            }

            // --------------------------------------------------
            // 🧩 SAFE DOMAIN COMPOUND (dictionary + dictionary)
            // --------------------------------------------------
            if (semanticClass == "domain_compound_valid")
            {
                AUTH_SAFE_COMPOUND++;
                Trace($"AUTHORITY_SUPPRESS safe_domain_compound='{norm}'");
                TraceCSV("AUTHORITY", "suppress", norm, "safe_domain_compound");
                return null; // suppress
            }

            bool Has(string tag) => !string.IsNullOrEmpty(semanticClass) && semanticClass.Contains(tag);

            bool IsSchemaSuffixLeftUnknown(string n)
            {
                string[] schemaSuffixes = { "terminal", "connector", "joint", "bus" };

                foreach (var suf in schemaSuffixes)
                {
                    if (!n.EndsWith(suf, StringComparison.OrdinalIgnoreCase)) continue;
                    if (n.Length <= suf.Length + 2) continue;

                    var left = n.Substring(0, n.Length - suf.Length);

                    bool leftIsVocab =
                        OPTION_CODES.Contains(left) ||
                        VOCABULARY["english"].Contains(left) ||
                        VOCABULARY["technical"].Contains(left) ||
                        VOCABULARY["whitelist"].Contains(left) ||
                        VOCABULARY["abbrev"].Contains(left);

                    // left is NOT vocab → this is exactly "sensterminal" / "supllyterminal"
                    return !leftIsVocab;
                }

                return false;
            }

            bool schemaSuffixLeftUnknown = IsSchemaSuffixLeftUnknown(norm);
            Trace($"SCHEMA_SUFFIX_CHECK token='{norm}' leftUnknown={schemaSuffixLeftUnknown}");
            // --------------------------------------------------
            // Preserve potential typos like "sensterminal"
            // Do not treat as schema glue; allow normal spellcheck
            // --------------------------------------------------
            if (schemaSuffixLeftUnknown)
            {
                Trace($"AUTH_ALLOW schema_suffix_left_unknown='{norm}'");
                return reason;
            }
            
            bool isHardStructural =
                Has("connector_namespace") ||
                Has("connector_layout_glue") ||
                Has("numeric_suffix_identifier") ||
                (
            !schemaSuffixLeftUnknown &&   // ✅ KEY: don’t hard-kill schema-suffix-left-unknown
            !string.IsNullOrEmpty(semanticClass) &&
            semanticClass.StartsWith("connector_schema_", StringComparison.Ordinal)
        );

            if (isHardStructural)
            {
                AUTH_STRUCTURAL_SUPPRESS++;
                return null;
            }

            // --------------------------------------------------
            // 🧩 Unified Compound Suppression (KISS v12.6)
            // --------------------------------------------------
            if (reason != "unrecognized_word" &&
                semanticClass == "compound_glue")
            {
                AUTH_SAFE_COMPOUND++;
                return null;
            }

            if (!IsEditDistance && !schemaSuffixLeftUnknown && (
                Has("stopword_prefix_chain") ||
                Has("stopword_suffix_chain") ||
                Has("layout_matrix_glue") ||
                Has("structural_layout_chain") ||
                Has("nissan_structural_chain")
            ))
            {
                AUTH_STRUCTURAL_SUPPRESS++;
                return null;
            }

            // --------------------------------------------------
            // glued_abbrev — only suppress if not confirmed typo
            // --------------------------------------------------
            if (!IsEditDistance && Has("glued_abbrev"))
            {
                AUTH_STRUCTURAL_SUPPRESS++;
                return null;
            }

            // ============================================================
            // 🧭 Reviewer Noise Suppression — v12.5 Authority Tuning
            // Freeze-safe: presentation only
            // ============================================================

            if (!string.IsNullOrEmpty(authorityHint))
            {
                switch (authorityHint)
                {
                    case "tier0_lock":
                        AUTH_TIER0_BYPASS++;
                        Trace($"AUTHORITY_BYPASS tier0_lock='{norm}'");
                        return null;

                    case "route_whitelist":
                        Trace($"AUTHORITY_BYPASS whitelist='{norm}'");
                        return null;

                    case "pass_through":
                        break;
                }
            }

            // ============================================================
            // 1️⃣ UNRECOGNIZED WORD CLEANUP ONLY
            // ============================================================
            if (reason == "unrecognized_word")
            {
                {
                    // --------------------------------------------------------
                    // Connector schema glue
                    // --------------------------------------------------------


                    var dictEn = VOCABULARY["english"];
                    var dictTech = VOCABULARY["technical"];
                    var dictAbbrev = VOCABULARY["abbrev"];
                    var white = VOCABULARY["whitelist"];
                    var codes = VOCABULARY["option_codes"];


                }
            }
            return reason;
        }


        #endregion AUTHORITY STAGE

        #region SEMANTIC CLASSIFICATION

        static bool LooksLikeConnectorDirectionSignal(string norm)
        {
            if (norm.Length < 4 || norm.Length > 7)
                return false;

            // directional prefixes used in WD
            if (norm.StartsWith("rh") || norm.StartsWith("lh"))
            {
                var signal = norm.Substring(2);

                // short signal codes like cpu, hd, gnd
                if (signal.Length >= 2 && signal.Length <= 4)
                    return true;
            }

            // pure signal tokens like sgnd
            if (norm.Length == 4 && norm.EndsWith("gnd"))
                return true;

            return false;
        }

        static bool LooksLikeDirectionalLayoutCompound(string norm)
        {
            string[] layoutWords =
            {
        "front","rear","outer","inner",
        "upper","lower","left","right",
        "seat","line","map","can","usb"
    };

            foreach (var w in layoutWords)
            {
                if (norm.StartsWith(w))
                {
                    var rest = norm.Substring(w.Length);

                    if (rest.Length >= 3)
                    {
                        Trace($"SEM_LAYOUT_COMPOUND {norm}");
                        return true;
                    }
                }

                if (norm.EndsWith(w))
                {
                    var start = norm.Substring(0, norm.Length - w.Length);

                    if (start.Length >= 3)
                        return true;
                }
            }
            return false;
        }

        private static bool LooksLikeOcrGarbage(string word)
        {
            if (word.Length < 4)
                return false;

            // repeated bigram (ecec, swsw)
            if (word.Length == 4 && word.Substring(0, 2) == word.Substring(2, 2))
                return true;

            // repeated pattern like nxnxnx
            if (Regex.IsMatch(word, @"^(.{2,3})\1{2,}$"))
                return true;

            int repeats = 0;
            for (int i = 1; i < word.Length; i++)
            {
                if (word[i] == word[i - 1])
                    repeats++;
            }

            if (repeats >= 3)
                return true;

            int vowels = word.Count(c => "aeiou".Contains(c));
            if (vowels == 0)
                return true;

            return false;
        }

        static bool LooksLikeConnectorMatrixEcho(string norm)
        {
            if (norm.Length % 2 != 0)
                return false;

            int half = norm.Length / 2;

            var left = norm.Substring(0, half);
            var right = norm.Substring(half);

            return left == right;
        }

        private static bool LooksLikeLayoutMatrixToken(string norm)
        {
            if (norm.Length < 12)
                return false;

            int hits = 0;

            foreach (var s in LAYOUT_SIGNALS)
            {
                if (norm.Contains(s))
                    hits++;
            }

            if (hits >= 2)
                return true;

            if (Regex.IsMatch(norm, @"([a-z]{3,})\1"))
                return true;

            return false;
        }

        private static bool LooksLikeDenseLayoutToken(string norm)
        {
            if (norm.Length < 14)
                return false;

            int hits = 0;

            foreach (var s in LAYOUT_SIGNALS)
            {
                if (norm.Contains(s))
                    hits++;
            }

            double density = (double)hits / norm.Length;

            if (hits >= 3 && density > 0.08)
                return true;

            if (hits >= 4)
                return true;

            return false;
        }

   
        private static readonly HashSet<string> CONNECTOR_MANUFACTURERS =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "molex",
                "renault",
                "sumitomo",
                "tconcept",
                "tyco",
                "yazaki",
                "yzk"       // ⭐ VERIFIED from connector views
            };

        // ============================================================
        // 🧠 PIPELINE CONTRACT — SEMANTIC CLASSIFICATION
        // ------------------------------------------------------------
        // 🔒 v12.5 FREEZE: Ordering below MUST NOT change without version bump.
        //
        // This stage assigns identity ONLY.
        // It MUST NOT:
        //
        //   ❌ suppress tokens
        //   ❌ depend on dictionary authority
        //   ❌ perform rejection
        //
        // This stage MAY:
        //
        //   ✔ detect connector schema patterns
        //   ✔ detect structural WD chains
        //   ✔ expose learning telemetry triggers
        //
        // Order matters:
        //
        //   1️⃣ Stopword / structural chains
        //   2️⃣ Connector namespace detection
        //   3️⃣ Manufacturer prefix detection
        //   4️⃣ Multi-domain compounds
        //   5️⃣ Layout glue
        //   6️⃣ Schema suffix patterns
        //
        // IMPORTANT:
        // Connector namespace detection MUST occur BEFORE
        // multi-domain compound or layout glue checks,
        // otherwise manufacturer learning will never fire.
        // ============================================================

        private static string? ClassifyTokenSemantic(TokenContext ctx)
        {
            var norm = ctx.Norm;

            // ============================================================
            // 🧊 SEMANTIC ORDER FREEZE — v12.5.1
            // ------------------------------------------------------------
            // The order of checks below is contractually frozen.
            // Reordering may break:
            //   • Manufacturer learning
            //   • Multi-domain detection
            //   • Edit-distance precedence behavior
            //
            // Any change requires version bump.
            // ============================================================

            // ------------------------------------------------------------
            // ⭐ STOPWORD CHAINS (MUST RUN FIRST)
            // ------------------------------------------------------------
            foreach (var stop in STOPWORD_GLUE)
            {
                // STOPWORD + REAL
                if (norm.StartsWith(stop) && norm.Length > stop.Length + 2)
                {
                    var right = NormalizeToken(norm.Substring(stop.Length));

                    // 🔬 PROBE — verify dictionary visibility
                    Trace(
                        $"PROBE_STOPWORD norm='{norm}' " +
                        $"right='{right}' " +
                        $"EN={VOCABULARY["english"].Contains(right)} " +
                        $"TECH={VOCABULARY["technical"].Contains(right)} " +
                        $"WHITE={VOCABULARY["whitelist"].Contains(right)}"
                    );

                    if (MASTER_VOCAB_CACHE.Contains(right))
                    {
                        return "stopword_prefix_chain";
                    }
                }

                // REAL + STOPWORD
                if (norm.EndsWith(stop) && norm.Length > stop.Length + 2)
                {
                    var left = NormalizeToken(norm.Substring(0, norm.Length - stop.Length));

                    if (MASTER_VOCAB_CACHE.Contains(left))
                    {
                        return "stopword_suffix_chain";
                    }
                }
            }

            // ------------------------------------------------------------
            // 🔌 CONNECTOR TYPE SCHEMA DETECTOR (WD Connector Views)
            // Example:
            //   typerosenberger59z117c01lconnector
            // Freeze-safe: semantic label only
            // ------------------------------------------------------------

            if (norm.StartsWith("type") && norm.Contains("connector"))
            {
                return "connector_namespace";
            }

            // ------------------------------------------------------------
            // 🔌 SHORT TYPE NAMESPACE (Connector View shorthand)
            // Example: typeamph, typehsd, typesmk
            // Freeze-safe: semantic label only
            // ------------------------------------------------------------
            if (norm.StartsWith("type") &&
                norm.Length >= 7 &&                 // "type" + ≥3 letters
                norm.Substring(4).All(char.IsLetter))
            {
                return "connector_namespace";
            }

            // ------------------------------------------------------------
            // 🔌 CONNECTOR NAMESPACE (Tier-0 structural identifier)
            // Runs BEFORE short-token logic
            // ------------------------------------------------------------
            if (ConnectorNamespaceClassifier.LooksLikeConnectorNamespace(norm))
                return "connector_namespace";

            if (norm.Length <= 3)
                return "short_token_candidate";

            // connector table column merge: terminal + color + schema word
            if (Regex.IsMatch(norm, @"^[a-z]\d[a-z](bus|terminal|connector)$"))
                return "connector_layout_glue";

            if (IsFullyStructuralChain(norm))
                return "structural_layout_chain";
            Trace($"MASTER_HAS ignition={MASTER_VOCAB_CACHE.Contains("ignition")}");

            // ------------------------------------------------------------
            // 🚗 Nissan structural chain (Phase-2 heuristic)
            // ------------------------------------------------------------
            if (LooksLikeNissanStructuralToken(norm))
                return "nissan_structural_chain";

            // ------------------------------------------------------------
            // 🔌 CONNECTOR MANUFACTURER PREFIX COMPOUND  ⭐ NEW
            // english/schema prefix + manufacturer
            // ------------------------------------------------------------
            foreach (var m in CONNECTOR_MANUFACTURERS)
            {
                if (norm.EndsWith(m))
                {
                    var prefix = norm.Substring(0, norm.Length - m.Length);

                    if (MASTER_VOCAB_CACHE.Contains(prefix) ||
                        STOPWORD_GLUE.Contains(prefix) ||
                        prefix == "type" || prefix == "name")
                        return "connector_manufacturer_prefix";
                }
            }

            // ------------------------------------------------------------
            // 🔹 SAFE 2-PART DOMAIN COMPOUND
            // ------------------------------------------------------------
            const int MIN_PART = 2;

            for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
            {
                var left = norm.Substring(0, i);
                var right = norm.Substring(i);

                if (MASTER_VOCAB_CACHE.Contains(left) &&
                    MASTER_VOCAB_CACHE.Contains(right))
                {
                    Trace($"COMPOUND_MATCH norm='{norm}' left='{left}' right='{right}'");
                    Trace($"VOCAB_HAS relay={MASTER_VOCAB_CACHE.Contains("relay")}");
                    Trace($"VOCAB_HAS starter={MASTER_VOCAB_CACHE.Contains("starter")}");
                    Trace($"VOCAB_HAS system={MASTER_VOCAB_CACHE.Contains("system")}");
                    Trace($"VOCAB_HAS battery={MASTER_VOCAB_CACHE.Contains("battery")}");
                    Trace($"VOCAB_HAS fuse={MASTER_VOCAB_CACHE.Contains("fuse")}");
                    return "compound_glue";
                }
            }
    
            // ------------------------------------------------------------
            // Directional layout compounds
            // ------------------------------------------------------------
            if (LooksLikeDirectionalLayoutCompound(norm))
                return "layout_matrix_glue";

            // ------------------------------------------------------------
            // Connector direction signal codes
            // ------------------------------------------------------------
            if (LooksLikeConnectorDirectionSignal(norm))
                return "layout_matrix_glue";

            // ------------------------------------------------------------
            // Layout matrix tokens
            // ------------------------------------------------------------
            if (LooksLikeLayoutMatrixToken(norm) ||
                LooksLikeDenseLayoutToken(norm))
                return "layout_matrix_glue";

            // ------------------------------------------------------------
            // 🔌 TYPE + MANUFACTURER CONNECTOR STRING (Connector Views)
            // Example: typerosenberger59z117c01lconnector
            // Freeze-safe: semantic only
            // ------------------------------------------------------------
            if (norm.StartsWith("type") && norm.EndsWith("connector"))
            {
                return "connector_namespace";
            }

            // ------------------------------------------------------------
            // CONNECTOR SCHEMA SUFFIXES
            // ------------------------------------------------------------
            if (norm.EndsWith("terminal"))
            {
                var left = norm.Substring(0, norm.Length - "terminal".Length);

                string[] schemaPrefixes = { "name", "wire", "line", "unit", "harness", "signal", "joint", "terminal" };

                if (schemaPrefixes.Any(p => left.StartsWith(p)))
                    return "connector_schema_terminal";

                if (left.Length <= 3)
                    return "connector_schema_terminal";
            }

            if (norm.EndsWith("connector"))
                return "connector_schema_connector";

            if (norm.EndsWith("joint"))
                return "connector_schema_joint";

            if (norm.EndsWith("bus"))
                return "connector_schema_bus";

            if (CONNECTOR_MANUFACTURERS.Any(m => norm.Contains(m)))
                return "connector_manufacturer";


            // ------------------------------------------------------------
            // 🔁 CONNECTOR MATRIX ECHO
            // ------------------------------------------------------------
            if (LooksLikeConnectorMatrixEcho(norm))
                return "OCR_Garbage";

            // ------------------------------------------------------------
            // OCR garbage patterns
            // ------------------------------------------------------------
            if (LooksLikeOcrGarbage(norm))
                return "OCR_Garbage";

            // ------------------------------------------------------------
            // ⭐ CONNECTOR SCHEMA CHAIN (WD table merges)
            // ------------------------------------------------------------
            foreach (var stop in STOPWORD_GLUE)
            {
                int idx = norm.IndexOf(stop, StringComparison.Ordinal);
                if (idx > 2 && idx < norm.Length - 2)
                {
                    var left = norm.Substring(0, idx);
                    var right = norm.Substring(idx + stop.Length);

                    if (MASTER_VOCAB_CACHE.Contains(left) &&
                        MASTER_VOCAB_CACHE.Contains(right))
                    {
                        return "connector_schema_chain";
                    }
                }
            }
            // ⭐ FINAL FALLBACK — no semantic identity assigned
            return null;
        }

        #endregion SEMANTIC CLASSIFICATION

        #region CLASSIFICATION STAGE

        private static bool IsAlpha(string s) =>
            !string.IsNullOrEmpty(s) && s.All(char.IsLetter);

        private static string BasicClean(string text) =>
            (text ?? string.Empty).ToLowerInvariant().Trim()
                .Replace("–", "-")
                .Replace("—", "-");

        private static bool RejectToken(string tok)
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

        private static string? FindEditDistanceOneMatch(string token, HashSet<string> vocab)
        {
            if (string.IsNullOrEmpty(token))
                return null;

            // ------------------------------------------------------------
            // Short token guard — prevents edit-distance noise
            // ------------------------------------------------------------
            if (token.Length < 5)
                return null;

            foreach (var w in vocab)
            {
                if (string.IsNullOrEmpty(w))
                    continue;

                if (Math.Abs(token.Length - w.Length) > 1)
                    continue;

                if (w[0] != token[0])
                    continue;

                if (EditDistanceOne(token, w))
                    return w;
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

        //private static bool EditDistanceWithinThree(string a, string b)
        //{
        //    int lenA = a.Length;
        //    int lenB = b.Length;
        //
        //    if (Math.Abs(lenA - lenB) > 3)
        //        return false;

        //    int mismatches = 0;
        //    int i = 0, j = 0;

        //    while (i < lenA && j < lenB)
        //    {
        //        if (a[i] == b[j])
        //        {
        //            i++;
        //            j++;
        //            continue;
        //        }

        //       mismatches++;
        //        if (mismatches > 3)
        //            return false;
        //   
        //        if (lenA > lenB)
        //            i++;
        //        else if (lenB > lenA)
        //            j++;
        //        else
        //        {
        //            i++;
        //            j++;
        //        }
        //    }

        //  mismatches += (lenA - i) + (lenB - j);

        //           return mismatches <= 3;
        //     }
        #endregion CLASSIFICATION STAGE

        #region TOKEN CLASSIFIER (Tier-0 + Future Classifiers)

        private static string ClassifyEditDistanceToken(string norm)
        {
            string reason = "edit_distance_typo";

            // 🔒 True tier0 identifiers:
            // - ALL uppercase (original form)
            // - OR explicitly in abbrev dictionary
            // - OR contains digits (structural codes)

            bool isUppercase = norm.ToUpperInvariant() == norm;
            bool inAbbrevDict = VOCABULARY["abbrev"].Contains(norm);
            bool hasDigit = norm.Any(char.IsDigit);

            if ((isUppercase || inAbbrevDict || hasDigit) && norm.Length <= 6)
                return "tier0_identifier";

            return reason;
        }

        #endregion TOKEN CLASSIFIER (Tier-0 + Future Classifiers)

        // ============================================================
        // 🧩 POST-AUTHORITY GLUE FILTER (v12.6)
        // ------------------------------------------------------------
        // Second-pass refinement.
        // Detects abbrev/option codes (and tiny glue words) glued to
        // valid dictionary words, plus ordinal glue (port2nd).
        //
        // DOES NOT touch semantic/authority layers.
        // ONLY removes false positives from result.Miss output.
        // ============================================================
        public static void PostProcessGluedAbbrevArtifacts(SpellcheckResult result)
        {
            var dictEn = VOCABULARY["english"];
            var dictTech = VOCABULARY["technical"];
            var dictWhite = VOCABULARY["whitelist"];
            var dictAbbrev = VOCABULARY["abbrev"];

            var glueWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "on", "out", "in"
    };

            var toRemove = new List<string>();

            foreach (var token in result.Miss.Keys.ToList())
            {
                var norm = NormalizeToken(token);
                if (string.IsNullOrWhiteSpace(norm))
                    continue;

                // ------------------------------------------------------------
                // ORDINAL GLUE
                // ------------------------------------------------------------
                if (Regex.IsMatch(norm, @"^[a-z]+(1st|2nd|3rd|[4-9]th)$", RegexOptions.IgnoreCase))
                {
                    toRemove.Add(token);
                    continue;
                }

                // ------------------------------------------------------------
                // SCHEMA SUFFIX GLUE
                // ------------------------------------------------------------
                string[] schemaSuffixes = { "terminal", "connector", "joint", "bus" };

                bool removedBySchema = false;

                foreach (var suf in schemaSuffixes)
                {
                    if (!norm.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (norm.Length <= suf.Length + 2)
                        continue;

                    var leftPart = norm.Substring(0, norm.Length - suf.Length);

                    bool leftKnown =
                        dictEn.Contains(leftPart) ||
                        dictTech.Contains(leftPart) ||
                        dictWhite.Contains(leftPart) ||
                        dictAbbrev.Contains(leftPart) ||
                        OPTION_CODES.Contains(leftPart);

                    if (leftKnown || leftPart.Length <= 4)
                    {
                        toRemove.Add(token);
                        removedBySchema = true;
                        break;
                    }
                }

                if (removedBySchema)
                    continue;

                // ------------------------------------------------------------
                // PROVABLE GLUE SPLIT
                // ------------------------------------------------------------
                const int MIN_PART = 2;

                for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
                {
                    var leftPart = norm.Substring(0, i);
                    var rightPart = norm.Substring(i);

                    bool leftAbbrevLike =
                        dictAbbrev.Contains(leftPart) ||
                        OPTION_CODES.Contains(leftPart) ||
                        glueWords.Contains(leftPart);

                    bool rightAbbrevLike =
                        dictAbbrev.Contains(rightPart) ||
                        OPTION_CODES.Contains(rightPart) ||
                        glueWords.Contains(rightPart);

                    bool leftReal =
                        dictEn.Contains(leftPart) ||
                        dictTech.Contains(leftPart) ||
                        dictWhite.Contains(leftPart);

                    bool rightReal =
                        dictEn.Contains(rightPart) ||
                        dictTech.Contains(rightPart) ||
                        dictWhite.Contains(rightPart);

                    if ((leftAbbrevLike && rightReal) ||
                        (leftReal && rightAbbrevLike))
                    {
                        toRemove.Add(token);
                        break;
                    }
                }
            }

            // ------------------------------------------------------------
            // FINAL REMOVAL PASS (OUTSIDE ALL LOOPS)
            // ------------------------------------------------------------
            foreach (var removeToken in toRemove)
            {
                result.Miss.Remove(removeToken);
                result.Pages.Remove(removeToken);
                result.SurvivorReasons.Remove(removeToken);
                result.CorrectionHints.Remove(removeToken);
                result.ZeroMatchPages.Remove(removeToken);
                result.ZeroMatchRegion.Remove(removeToken);
            }
        }

        #region REPORTING OUTPUT

        private static bool IsGluedWordNoise(string norm)
        {
            if (norm.Length < 6)
                return false;

            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];
            var abbrev = VOCABULARY["abbrev"];

            const int MIN_PART = 2;

            for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
            {
                var left = norm.Substring(0, i);
                var right = norm.Substring(i);

                bool leftWord =
                       dict.Contains(left)
                    || tech.Contains(left)
                    || abbrev.Contains(left);

                bool rightWord =
                       dict.Contains(right)
                    || tech.Contains(right)
                    || abbrev.Contains(right);

                if (leftWord && rightWord)
                {
                    return true;
                }

                if (STOPWORD_GLUE.Contains(left) && rightWord)
                {
                    return true;
                }

                if (leftWord && STOPWORD_GLUE.Contains(right))
                {
                    return true;
                }
            }

            return false;
        }

        public static void WriteZeroMatchAudit(
            string path,
            SpellcheckResult result,
            Dictionary<string, HashSet<int>> visualHits)
        {
            var lines = new List<string>();
            lines.Add("token\tpages\tregion\tvisual_hits");

            foreach (var kv in result.ZeroMatchPages.OrderBy(k => k.Key))
            {
                string token = kv.Key;
                var pagesStr = string.Join(",", kv.Value.OrderBy(p => p));

                var region =
                    result.ZeroMatchRegion.ContainsKey(token)
                        ? result.ZeroMatchRegion[token]
                        : "";

                int hitCount =
                    visualHits.ContainsKey(token)
                        ? visualHits[token].Count
                        : 0;

                lines.Add($"{token}\t{pagesStr}\t{region}\t{hitCount}");
            }

            File.WriteAllLines(path, lines);
        }

        public class ReportRow
        {
            public string Word { get; set; } = "";
            public string Norm { get; set; } = "";
            public int Count { get; set; }
            public string Pages { get; set; } = "";
            public string Authority { get; set; } = "";
            public string Semantic { get; set; } = "";
            public string FinalReason { get; set; } = "";
            public bool HasVisual { get; set; } = false;
        }
        public static void WriteTxtReport(
            string outTxtPath,
            string pdfName,
            string inputPdfPath,
            string evidencePdfPath,
            SpellcheckResult result,
            int minCount)
        {
            var lines = new List<string>
            {
                $"Spellcheck report: {pdfName}",
                new string('=', 40),
                string.Empty
            };

            // ------------------------------------------------------------
            // 🧭 GROUPED REPORT WRITER (freeze-safe presentation layer)
            // ------------------------------------------------------------

            var rows =
                result.Miss
                    .Where(kv => kv.Value >= minCount)
                    .Select(kv =>
                    {
                        var word = kv.Key;
                        var norm = NormalizeToken(word);

                        if (!result.SurvivorReasons.TryGetValue(word, out var authorityReason) ||
                            string.IsNullOrWhiteSpace(authorityReason))
                            return null;

                        result.SemanticTelemetry.TryGetValue(norm, out var semantic);

                        var pages = result.Pages.ContainsKey(word)
                            ? string.Join(",", result.Pages[word].OrderBy(x => x))
                            : "";

                        string finalReason =
                            string.IsNullOrEmpty(semantic)
                                ? authorityReason
                                : $"{authorityReason}|{semantic}";

                        return new ReportRow
                        {
                            Word = word,
                            Norm = norm,
                            Count = kv.Value,
                            Pages = pages,
                            Authority = authorityReason,
                            Semantic = semantic ?? "unknown_semantic",
                            FinalReason = finalReason,
                            HasVisual = VISUAL_HITS.ContainsKey(norm) && VISUAL_HITS[norm].Count > 0,
                        };
                    })
                    .Where(r => r != null)
                    .Select(r => r!)
                    .ToList();

            // ------------------------------------------------------------
            // 🧩 UNGLUE REAL-WORD COMPOUNDS (post-authority refinement)
            // ------------------------------------------------------------
            rows.RemoveAll(r =>
                r.Authority == "unrecognized_word" &&
                LooksLikeOcrGarbage(r.Norm)
            );

            rows.RemoveAll(r =>
                (r.Authority == "unrecognized_word" ||
                r.Authority == "edit_distance_typo" ||
                r.Authority == "probable_typo") &&
                CanUnglueRealWords(r.Norm)
            );

            rows.RemoveAll(r =>
            {
                bool shouldRemove =
                    (r.Authority == "unrecognized_word" ||
                     r.Authority == "edit_distance_typo" ||
                     r.Authority == "probable_typo") &&
                    CanSegmentWithOptionCodes(r.Norm);

                if (shouldRemove)
                    Trace($"SEGMENT_REMOVE token='{r.Norm}' authority='{r.Authority}'");

                return shouldRemove;
            });

            rows.RemoveAll(r =>
             IsPrefixNoise(r.Norm)
            );

            var reviewRows = rows
                .Where(r => IsReviewerFacing(r))
                .Select(r => new ReviewerRow
                {
                    Word = r.Word,
                    Pages = r.Pages,
                    Region = r.Semantic.StartsWith("connector") ? "connector" : "body"
                })
                .OrderBy(r => r.Word)
                .ToList();

            try
            {
                PdfHighlighter.WriteHighlightedPdf(
                    inputPdfPath,
                    evidencePdfPath,
                    reviewRows);
            }
            catch (Exception ex)
            {
                // Do NOT fail the run just because evidence rendering failed
                lines.Add("");
                lines.Add("⚠ Evidence PDF generation failed:");
                lines.Add(ex.ToString());
            }

            // ------------------------------------------------------------
            // ⭐ ORDERING STRATEGY
            // semantic → authority → count desc → word
            // ------------------------------------------------------------

            var filtered = rows
                .Where(r => IsReviewerFacing(r))
                .OrderBy(x => x.Semantic)
                .ThenBy(x => x.Authority)
                .ThenByDescending(x => x.Count)
                .ThenBy(x => x.Word);

            foreach (var r in filtered)
            {
                var visualTag = r.HasVisual ? "" : "\tNO_VISUAL_HIT";
                lines.Add($"{r.Word}\t{r.Count}\tpages:{r.Pages}\t{r.FinalReason}{visualTag}");
            }

            File.WriteAllLines(outTxtPath, lines);
        }

        private static bool IsReviewerFacing(ReportRow r)
        {
            // 1) hard exclude by semantic
            if (r.Semantic.StartsWith("connector")) return false;
            if (r.Semantic.Contains("stopword")) return false;
            if (r.Semantic.Contains("structural_layout_chain")) return false;
            if (r.Semantic.Contains("layout_matrix_glue") &&
                r.FinalReason != "edit_distance_typo" &&
                r.FinalReason != "probable_typo")
            {
                return false;
            }
            if (r.Semantic.Contains("numeric_suffix_identifier")) return false;

            // 2) abbrev-ish cleanup
            //if (r.Word.Length <= 4 && r.Word.All(c => char.IsLetter(c))) return false;

            // 3) optional: exclude multi_domain_compound in reviewer mode
            // if (r.Semantic.Contains("multi_domain_compound")) return false;

            return true;
        }
        private static bool CanUnglueRealWords(string norm)
        {
            if (norm.Length < 6) return false;

            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];
            var white = VOCABULARY["whitelist"];

            bool IsRealWord(string s)
            {
                if (IsBlockedCompoundFragment(s))
                    return false;

                // allow normal words
                if (s.Length >= 4 && (dict.Contains(s) || tech.Contains(s) || white.Contains(s)))
                    return true;

                // allow short technical tokens
                if (s.Length >= 3 && tech.Contains(s))
                    return true;

                // allow structural units (front/rear/up/down/etc)
                if (STRUCTURAL_UNITS.Contains(s))
                    return true;

                return false;
            }

            var memo = new Dictionary<int, bool>();

            bool SplitFrom(int idx, int parts)
            {
                if (idx == norm.Length) return parts >= 2;
                if (memo.TryGetValue(idx, out var cached)) return cached;

                for (int len = 3; idx + len <= norm.Length; len++)
                {
                    var seg = norm.Substring(idx, len);

                    if (IsRealWord(seg))
                    {
                        if (SplitFrom(idx + len, parts + 1))
                            return memo[idx] = true;
                    }
                }

                return memo[idx] = false;
            }

            return SplitFrom(0, 0);
        }

        private static bool CanSegmentWithOptionCodes(string norm)
        {
            string[] schemaSuffixes = { "terminal", "connector", "joint", "bus" };

            foreach (var suf in schemaSuffixes)
            {
                if (norm.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            if (norm.Length < 4) return false;
            
            // avoid breaking real words like "sens"
            if (norm.All(char.IsLetter) && norm.Length <= 4)
                return false;

            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];
            var white = VOCABULARY["whitelist"];
            var abbrev = VOCABULARY["abbrev"];
            var options = OPTION_CODES;

            bool IsRealWord(string s) =>
                s.Length >= 4 &&
                !IsBlockedCompoundFragment(s) &&
                (dict.Contains(s) || tech.Contains(s) || white.Contains(s));

            bool IsOptionLike(string s) =>
                s.Length >= 2 &&
                (abbrev.Contains(s) || options.Contains(s));

            var memo = new Dictionary<(int idx, bool hasReal, bool hasOption), bool>();

            bool SplitFrom(int idx, bool hasReal, bool hasOption, int segments)
            {
                if (idx == norm.Length)
                {
                    // allow option-code chains like RHHD, SWSW, ECEC
                    if (hasOption && !hasReal && segments >= 2)
                        return true;

                    // allow mixed real+option compounds
                    if (hasReal && hasOption)
                        return true;

                    return false;
                }

                var key = (idx, hasReal, hasOption);
                if (memo.TryGetValue(key, out var cached))
                    return cached;

                for (int len = 2; len <= 2 && idx + len <= norm.Length; len++)
                {
                    var seg = norm.Substring(idx, len);

                    if (IsRealWord(seg))
                    {
                        if (SplitFrom(idx + len, true, hasOption, segments + 1))
                            return memo[key] = true;
                    }
                    else if (IsOptionLike(seg))
                    {
                        if (SplitFrom(idx + len, hasReal, true, segments + 1))
                            return memo[key] = true;
                    }
                }

                return memo[key] = false;
            }

            return SplitFrom(0, false, false, 0);
        }

        public static void WriteDebugTokenView(string path, SpellcheckResult result)
        {
            var lines = new List<string>();
            lines.Add("raw_token\tnormalized\tdecision");

            foreach (var kv in result.TokenDecisions.OrderBy(k => k.Key))
            {
                var raw = kv.Key;
                var decision = kv.Value;
                var norm = NormalizeToken(raw);

                lines.Add($"{raw}\t{norm}\t{decision}");
            }

            File.WriteAllLines(path, lines);
        }

        public static void WriteAuthoritySuppressedView(string path, SpellcheckResult result)
        {
            var lines = new List<string>();
            lines.Add("raw_token\tnormalized\tdecision");

            foreach (var kv in result.TokenDecisions.OrderBy(k => k.Key))
            {
                var raw = kv.Key;
                var decision = kv.Value;
                var norm = NormalizeToken(raw);

                if (decision == "suppressed_by_authority")
                {
                    lines.Add($"{raw}\t{norm}\t{decision}");
                }
            }
        }




        #endregion REPORTING OUTPUT
    }
}