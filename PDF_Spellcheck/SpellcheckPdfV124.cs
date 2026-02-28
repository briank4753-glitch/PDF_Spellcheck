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
                // ["phrases"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                ["english"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                ["technical"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                ["abbrev"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                ["common_base"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                ["whitelist"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            };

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
        // Freeze-safe: NO pipeline impact
        // ============================================================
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
                "contol",
                "tranceiver",
                "suplly",
                "swith",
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

        public static HashSet<string> OPTION_CODES =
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

        // ============================================================
        // 🧩 MULTI DOMAIN COMPOUND DETECTOR — Freeze Safe
        // ============================================================
        private static bool IsMultiDomainCompound(string norm)
        {
            if (norm.Length < 8) return false;

            for (int i = 4; i <= norm.Length - 4; i++)
            {
                var left = norm.Substring(0, i);
                var right = norm.Substring(i);

                if (left.Length >= 4 &&
                    right.Length >= 4 &&
                    MASTER_VOCAB_CACHE.Contains(left) &&
                    MASTER_VOCAB_CACHE.Contains(right))
                {
                    return true;
                }
            }

            return false;
        }
        public static string NormalizeToken(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            var t = text.ToLowerInvariant().Trim();
            t = t.Replace("–", "-").Replace("—", "-");
            t = t.Replace("-", "").Replace("/", "").Replace(" ", "");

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
            HashSet<string> dictionary,
            HashSet<string> allowTerms,
            int minLen,
            Action<string>? progress = null)
        {
            int connectorStartPage = FindConnectorStartPage(pageTexts);

            Trace($"CONNECTOR_START_PAGE={connectorStartPage}");

            ResetTrace();

            Trace($"MASTER_VOCAB_CACHE size={MASTER_VOCAB_CACHE.Count}");
            Trace($"DICT_HAS steering={dictionary.Contains("steering")}");
            Trace($"TECH_HAS steering={VOCABULARY["technical"].Contains("steering")}");
            Trace($"MASTER_HAS steering={MASTER_VOCAB_CACHE.Contains("steering")}");

            TRACE_TOTAL_TOKENS = 0;
            TRACE_REJECTED = 0;
            TRACE_EDIT_DISTANCE = 0;
            TRACE_AUTHORITY_SUPPRESSED = 0;

            Trace("==================================================");
            Trace("TRACE START — SpellcheckTokensWithPages");
            Trace($"minLen={minLen} allowTerms={allowTerms?.Count ?? 0} dictSize={dictionary?.Count ?? 0}");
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

                    // ============================================================
                    // 🧠 MASTER VOCABULARY AUTHORITY (freeze-safe)
                    // ============================================================
                    if (dictionary.Contains(norm) ||
                        allowTerms.Contains(norm) ||
                        VOCABULARY["technical"].Contains(norm) ||
                        VOCABULARY["abbrev"].Contains(norm) ||
                        VOCABULARY["whitelist"].Contains(norm))
                    {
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
                    Trace($"SEMANTIC norm='{norm}' class='{semanticClass}'");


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

                    TraceWatch($"SEEN raw='{tok}'", norm);
                    TraceWatch($"TOK raw='{tok}' norm='{norm}' page={pageNo}", norm);
                    TraceCSV("SEEN", "raw", tok, $"norm={norm}");
                    TraceCSV("TOK", "norm", norm, "", $"page={pageNo}");
                    TraceCSV("NORMALIZE", "map", tok, "", $"→{norm}");

                    // ------------------------------------------------------------
                    // 🧠 SEMANTIC-AWARE REJECT GATE (v12.5 LEARNING SAFE)
                    // Allow structural / connector namespace tokens to bypass
                    // numeric rejection so learning can observe them.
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

                    if (!allowStructuralBypass && RejectToken(norm, dictionary))
                    {
                        TRACE_REJECTED++;
                        Trace($"CHECK RejectToken('{tok}')");
                        result.TokenDecisions[t] = "rejected_by_heuristic";
                        Trace($"REJECTED_BY_HEURISTIC norm='{norm}' raw='{tok}'");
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

                    if (dictionary.Contains(norm))
                    {
                        result.TokenDecisions[t] = "dictionary_word";
                        continue;
                    }

                    if (IsWatched(norm))
                    {
                        Trace($"WATCH_DICT_CHECK norm='{norm}' " +
                              $"EN={VOCABULARY["english"].Contains("control")} " +
                              $"TECH={VOCABULARY["technical"].Contains("control")} " +
                              $"DICT_PARAM={dictionary.Contains("control")} " +
                              $"MASTER={MASTER_VOCAB_CACHE.Contains("control")}");
                    }

                    string? match = null;

                    // ------------------------------------------------------------
                    // 🧠 EDIT DISTANCE GATING — v12.5.2 CLEAN
                    // ------------------------------------------------------------

                    bool isStructural =
                           semanticClass?.Contains("stopword") == true
                        || semanticClass?.Contains("structural") == true
                        || semanticClass?.StartsWith("connector_") == true
                        || semanticClass?.Contains("layout") == true
                        || semanticClass?.Contains("numeric_suffix_identifier") == true;

                    // Abbrev guard
                    bool isKnownAbbrev = VOCABULARY["abbrev"].Contains(norm);
                    bool isShortAllLetters = norm.Length <= 4 && norm.All(char.IsLetter);

                    // Only lexical tokens get edit-distance
                    if (!isStructural && !isKnownAbbrev && !isShortAllLetters)
                    {
                        match = FindEditDistanceOneMatch(norm, dictionary);
                    }

                    if (match != null)
                    {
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
                        }
                        if (IsWatched(norm))
                        {
                            Trace($"WATCH_EDIT_MATCH norm='{norm}' match='{match ?? "NULL"}'");
                        }
                        result.TokenDecisions[t] = $"{classificationReason}->{match}";
                        continue;
                    }

                    Trace($"TOK raw='{tok}' norm='{norm}' page={pageNo}");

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

                        result.SurvivorReasons[norm] = authorityReason;
                        result.TokenDecisions[t] = "unrecognized_word";
                    }

                    Trace($"SEMANTIC norm='{norm}' class='{semanticClass ?? "null"}'");
                }
            }
            WriteLearningSummary(result);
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

        private static bool IsSafePart(
            string part,
            HashSet<string> dictEn,
            HashSet<string> dictTech,
            HashSet<string> dictAbbrev)
        {
            if (string.IsNullOrWhiteSpace(part)) return false;
            if (part.Length == 1) return false; // avoids "a"+"terminal" type glue
            if (STOPWORD_GLUE.Contains(part))
                return true;

            return dictAbbrev.Contains(part) || dictTech.Contains(part) || dictEn.Contains(part);
        }

        private static bool LooksLikeSafeCompoundAuthority(
            string norm,
            HashSet<string> dictEn,
            HashSet<string> dictTech,
            HashSet<string> dictAbbrev,
            out string reason)
        {
            reason = "";

            if (norm.Length < 6) return false;

            const int MIN_PART = 2;

            for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
            {
                var left = norm.Substring(0, i);
                var right = norm.Substring(i);

                bool leftReal =
                       dictEn.Contains(left)
                    || dictTech.Contains(left);

                bool rightReal =
                       dictEn.Contains(right)
                    || dictTech.Contains(right);

                bool leftAbbrev = dictAbbrev.Contains(left);
                bool rightAbbrev = dictAbbrev.Contains(right);

                bool leftStop = STOPWORD_GLUE.Contains(left);
                bool rightStop = STOPWORD_GLUE.Contains(right);

                // ----------------------------------------------------
                // abbrev + real
                // ----------------------------------------------------
                if (leftAbbrev && rightReal)
                {
                    reason = "safe_compound_abbrev_real";
                    return true;
                }

                // ----------------------------------------------------
                // real + abbrev
                // ----------------------------------------------------
                if (leftReal && rightAbbrev)
                {
                    reason = "safe_compound_real_abbrev";
                    return true;
                }

                // ----------------------------------------------------
                // abbrev + stopword  (rhto)
                // ----------------------------------------------------
                if (leftAbbrev && rightStop)
                {
                    reason = "safe_compound_abbrev_stopword";
                    return true;
                }

                // ----------------------------------------------------
                // real + real
                // ----------------------------------------------------
                if (leftReal && rightReal)
                {
                    reason = "safe_compound_dictionary_dictionary";
                    return true;
                }
            }

            return false;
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

        private static bool LooksLikeGluedDictionaryWord(string norm)
        {
            if (norm.Length < 6) return false;

            const int MIN_PART = 2;

            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];
            var abbr = VOCABULARY["abbrev"];

            for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
            {
                var left = norm.Substring(0, i);
                var right = norm.Substring(i);

                // 🔒 Strict: abbrev must be meaningful length
                bool leftAbbrev = abbr.Contains(left) && left.Length >= 3;
                bool rightReal = dict.Contains(right) || tech.Contains(right);

                if (leftAbbrev && rightReal)
                {
                    if (IsWatched(norm))
                        Trace($"GLUED_FIRE norm='{norm}' left='{left}' right='{right}' leftAbbrev={leftAbbrev} rightReal={rightReal}");

                    Trace($"GLUED_SUPPRESS norm='{norm}' split='{left}+{right}'");
                    return true;
                }
            }

            return false;
        }
        private static bool LooksLikeStopwordGlue(string norm)
        {
            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];

            const int MIN_LEFT = 2;

            for (int i = MIN_LEFT; i < norm.Length; i++)
            {
                var left = norm.Substring(0, i);
                var right = norm.Substring(i);

                bool leftReal = dict.Contains(left) || tech.Contains(left);
                bool rightReal = dict.Contains(right) || tech.Contains(right);

                bool leftStop = STOPWORD_GLUE.Contains(left);
                bool rightStop = STOPWORD_GLUE.Contains(right);

                // REAL + STOPWORD
                if (leftReal && rightStop)
                {
                    Trace($"STOPWORD_GLUE norm='{norm}' split='{left}+{right}'");
                    TraceCSV("AUTHORITY", "suppress", norm, "unrecognized_word", "stopword_glue");
                    return true;
                }

                // STOPWORD + REAL   ⭐ THIS IS WHAT YOUR DATA NEEDS
                if (leftStop && rightReal)
                {
                    Trace($"STOPWORD_GLUE norm='{norm}' split='{left}+{right}'");
                    TraceCSV("AUTHORITY", "suppress", norm, "unrecognized_word", "stopword_glue");
                    return true;
                }

            }

            return false;
        }

        private static bool LooksLikeStopwordCompound(string norm)
        {
            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];
            var white = VOCABULARY["whitelist"];

            // ⭐ Handle REALWORD + STOPWORD (suffix)
            foreach (var stop in STOPWORD_GLUE)
            {
                if (norm.EndsWith(stop) && norm.Length > stop.Length + 2)
                {
                    var left = norm.Substring(0, norm.Length - stop.Length);

                    bool leftReal =
                        VOCABULARY["english"].Contains(left) ||
                        VOCABULARY["technical"].Contains(left) ||
                        VOCABULARY["whitelist"].Contains(left);

                    if (leftReal)
                    {
                        Trace($"STOPWORD_SUFFIX norm='{norm}' split='{left}+{stop}'");
                        return true;
                    }
                }
            }

            foreach (var stop in STOPWORD_GLUE)
            {
                int idx = norm.IndexOf(stop, StringComparison.Ordinal);
                if (idx < 2) continue;

                int rightLen = norm.Length - (idx + stop.Length);
                if (rightLen < 2) continue;

                var left = norm.Substring(0, idx);
                var right = norm.Substring(idx + stop.Length);

                bool leftReal = dict.Contains(left) || tech.Contains(left) || white.Contains(left);
                bool rightReal = dict.Contains(right) || tech.Contains(right) || white.Contains(right);

                if (leftReal && rightReal)
                {
                    Trace($"STOPWORD_COMPOUND norm='{norm}' split='{left}+{stop}+{right}'");
                    return true;
                }
            }

            return false;
        }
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

            bool IsVocab(string s) =>
                dict.Contains(s) || tech.Contains(s) || white.Contains(s) || abbrev.Contains(s); // ✅ ADD abbrev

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
            bool IsEditDistance =
                 reason == "edit_distance_typo" ||
                 reason == "probable_typo";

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
            bool Has(string tag) => !string.IsNullOrEmpty(semanticClass) && semanticClass.Contains(tag);

            // --------------------------------------------------
            // Structural suppressions
            // --------------------------------------------------
            bool isHardStructural =
      Has("connector_namespace") ||
      Has("connector_layout_glue") ||
      Has("numeric_suffix_identifier") ||
      (!string.IsNullOrEmpty(semanticClass) && semanticClass.StartsWith("connector_schema_"));

            if (isHardStructural)
            {
                AUTH_STRUCTURAL_SUPPRESS++;
                return null;
            }

            if (!IsEditDistance && (
                Has("stopword_prefix_chain") ||
                Has("stopword_suffix_chain") ||
                Has("side_structural_chain") ||
                Has("multi_domain_compound") ||
                Has("stopword_glue") ||
                Has("stopword_compound") ||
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
                    // 🔥 Guard: don't suppress typo+schema-word compounds (supllyterminal)
                    // If it ends with a schema word but the left side isn't vocab, surface it.
                    string[] schemaSuffixes = { "terminal", "connector", "joint", "bus" };
                    foreach (var suf in schemaSuffixes)
                    {
                        if (norm.EndsWith(suf) && norm.Length > suf.Length + 2)
                        {
                            var left = norm.Substring(0, norm.Length - suf.Length);

                            bool leftIsVocab =
                                VOCABULARY["english"].Contains(left) ||
                                VOCABULARY["technical"].Contains(left) ||
                                VOCABULARY["abbrev"].Contains(left) ||
                                VOCABULARY["whitelist"].Contains(left);

                            if (!leftIsVocab)
                            {
                                // Don't apply connector_schema_* suppression paths for this token
                                // (Let it survive as typo candidate)
                                break; // just break out; DO NOT return null
                            }
                        }
                    }
                    // --------------------------------------------------------
                    // Connector schema glue
                    // --------------------------------------------------------
                    string[] schemaPrefixes = { "name", "wire", "line", "unit", "harness", "signal", "joint" };

                    foreach (var prefix in schemaPrefixes)
                    {
                        if (norm.StartsWith(prefix) && norm.Length > prefix.Length)
                        {
                            AUTH_SCHEMA_GLUE++;
                            return null;
                        }
                    }

                    var dictEn = VOCABULARY["english"];
                    var dictTech = VOCABULARY["technical"];
                    var dictAbbrev = VOCABULARY["abbrev"];
                    var white = VOCABULARY["whitelist"];

                    // Glued abbrev
                    if (LooksLikeGluedDictionaryWord(norm))
                    {
                        AUTH_GLUED_ABBREV++;
                        return null;
                    }

                    // Safe compound authority
                    if (LooksLikeSafeCompoundAuthority(norm, dictEn, dictTech, dictAbbrev, out _))
                    {
                        AUTH_SAFE_COMPOUND++;
                        return null;
                    }

                    // Multi-domain compound
                    if (IsMultiDomainCompound(norm))
                    {
                        AUTH_SAFE_COMPOUND++;
                        return null;
                    }

                    // Safe chain
                    if (LooksLikeSafeCompoundChain(norm))
                    {
                        AUTH_SAFE_COMPOUND++;
                        return null;
                    }

                    // 2-part split
                    const int MIN_PART = 2;

                    for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
                    {
                        var left = norm.Substring(0, i);
                        var right = norm.Substring(i);

                        bool leftExact =
                               dictEn.Contains(left)
                            || dictTech.Contains(left)
                            || white.Contains(left)
                            || dictAbbrev.Contains(left);

                        bool rightExact =
                               dictEn.Contains(right)
                            || dictTech.Contains(right)
                            || white.Contains(right)
                            || dictAbbrev.Contains(right);

                        if (leftExact && rightExact)
                        {
                            AUTH_SAFE_COMPOUND++;
                            return null;
                        }
                    }

                    // ------------------------------------------------------------
                    // 🏷 OPTION CODE BOUNDARY (Authority Only — Last Pass)
                    // ------------------------------------------------------------

                    for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
                    {
                        var left = norm.Substring(0, i);
                        var right = norm.Substring(i);

                        bool leftIsOption = OPTION_CODES.Contains(left);
                        bool rightIsOption = OPTION_CODES.Contains(right);

                        bool leftIsVocab =
                               dictEn.Contains(left)
                            || dictTech.Contains(left)
                            || white.Contains(left)
                            || dictAbbrev.Contains(left);

                        bool rightIsVocab =
                               dictEn.Contains(right)
                            || dictTech.Contains(right)
                            || white.Contains(right)
                            || dictAbbrev.Contains(right);

                        if (leftIsOption && rightIsVocab)
                        {
                            AUTH_SAFE_COMPOUND++;
                            return null;
                        }

                        if (rightIsOption && leftIsVocab)
                        {
                            AUTH_SAFE_COMPOUND++;
                            return null;
                        }
                    }

                    // Stopword glue
                    if (LooksLikeStopwordGlue(norm) || LooksLikeStopwordCompound(norm))
                    {
                        AUTH_STOPWORD_GLUE++;
                        return null;
                    }
                }

                // ------------------------------------------------------------
                // 🔒 Edit-distance typos are NEVER suppressed by compound logic
                // ------------------------------------------------------------
                if (IsEditDistance)
                {
                    return reason;
                }
                // ============================================================
                // 2️⃣ GLOBAL PRESENTATION CLEANUP (applies to all reasons)
                // ============================================================

                // repeat pattern noise
                if (Regex.IsMatch(norm, @"([a-z]{2,})\1+") ||
                Regex.IsMatch(norm, @"^([a-z]{2})\1{1,}$"))
                {
                    return null;
                }

                // Only suppress ghost unrecognized tokens if not visually confirmed
                if (reason == "unrecognized_word" &&
                    !IsEditDistance &&
                    !VISUAL_HITS.ContainsKey(norm))
                {
                    return null;
                }
                // ============================================================
                // 3️⃣ DEFAULT — token survives
                // ============================================================

                return reason;
            }
            return reason;
        }


        #endregion AUTHORITY STAGE

        #region SEMANTIC CLASSIFICATION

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
            // THEN multi-domain
            // ------------------------------------------------------------
            if (IsMultiDomainCompound(norm))
            {
                return "multi_domain_compound";
            }

            if (LooksLikeStopwordGlue(norm))
                return "stopword_glue";

            if (LooksLikeStopwordCompound(norm))
                return "stopword_compound";

            if (LooksLikeGluedDictionaryWord(norm))
                return "glued_abbrev";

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

            // ✅ Only classify as schema-terminal when it looks like connector table glue,
            // not just any English compound ending in "terminal".
            if (norm.EndsWith("terminal"))
            {
                var left = norm.Substring(0, norm.Length - "terminal".Length);

                // known schema glue prefixes (same family as authority schemaPrefixes)
                string[] schemaPrefixes = { "name", "wire", "line", "unit", "harness", "signal", "joint", "terminal" };

                // 1) explicit schema prefix: nameTerminal, wireTerminal, etc.
                if (schemaPrefixes.Any(p => left.StartsWith(p)))
                    return "connector_schema_terminal";

                // 2) looks like a tiny column-merge artifact: e.g. "lgterminal", "pterminal", "1terminal"
                if (left.Length <= 3)
                    return "connector_schema_terminal";

                // otherwise: NOT schema glue; treat as normal token (let edit-distance do its job)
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

        private static string? FindEditDistanceOneMatch(string token, HashSet<string> dictionary)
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

        #region REPORTING OUTPUT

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
                            FinalReason = finalReason
                        };
                    })
                    .Where(r => r != null)
                    .Select(r => r!)
                    .ToList();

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
                lines.Add($"{r.Word}\t{r.Count}\tpages:{r.Pages}\t{r.FinalReason}");
            }

            File.WriteAllLines(outTxtPath, lines);
        }

        private static bool IsReviewerFacing(ReviewerRow r)
        {
            throw new NotImplementedException();
        }

        private static bool IsReviewerFacing(ReportRow r)
        {
            // 1) hard exclude by semantic
            if (r.Semantic.StartsWith("connector")) return false;
            if (r.Semantic.Contains("stopword")) return false;
            if (r.Semantic.Contains("structural_layout_chain")) return false;
            if (r.Semantic.Contains("layout_matrix_glue")) return false;
            if (r.Semantic.Contains("numeric_suffix_identifier")) return false;

            // 2) abbrev-ish cleanup
            if (r.Word.Length <= 4 && r.Word.All(c => char.IsLetter(c))) return false;

            // 3) optional: exclude multi_domain_compound in reviewer mode
            // if (r.Semantic.Contains("multi_domain_compound")) return false;

            return true;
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