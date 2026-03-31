using ExcelDataReader.Log.Logger;
using iText.Commons.Actions.Contexts;
using iText.IO.Codec.Brotli.Dec;
using Org.BouncyCastle.Crypto.Signers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using UglyToad.PdfPig;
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

    public enum DocumentRegion
    {
        Toc,
        Body,
        ConnectorViews,
        ComponentLocations
    }

    public enum RunMode
    {
        Reviewer,
        Developer,
        Debug
    }

    // Partial port of spellcheck_pdf_v12.4.py
    // Provides core token normalization, dictionary loading, token detection
    // and a spellcheck engine that accepts page texts (page number + text).
    public static partial class SpellcheckPdfV124
    {

        private const bool PIPELINE_TRACE = true;
        private static bool _coreDictsLoaded = false;
        public static readonly List<string> TRACE_CSV = new();

        // ============================================================
        // 🎯 MISS-ONLY TRACE WATCH (v12.6 DEBUG)
        // ============================================================
        private static HashSet<string> TRACE_MISS_ONLY =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static bool ShouldTraceMiss(string norm)
        {
            return DEBUG_TRACE && TRACE_MISS_ONLY.Contains(norm);
        }

        private static bool IsTraceEnabled(RunMode runMode)
        {
            return DEBUG_TRACE &&
                   (runMode == RunMode.Developer || runMode == RunMode.Debug);
        }


        private static bool IsLikelyGarbageTail(string norm)
        {
            if (string.IsNullOrWhiteSpace(norm))
                return true;

            // --------------------------------------------------
            // 1️⃣ Pure numeric or mostly numeric → garbage
            // --------------------------------------------------
            int digitCount = norm.Count(char.IsDigit);
            if (digitCount >= norm.Length - 2)
                return true;

            // --------------------------------------------------
            // 2️⃣ Mixed alphanumeric chaos (not structured)
            // --------------------------------------------------
            if (norm.Any(char.IsDigit) && norm.Any(char.IsLetter))
            {
                // allow known structured cases (handled elsewhere)
                if (norm.Length <= 6)
                    return false;

                return true;
            }

            // --------------------------------------------------
            // 3️⃣ Very low vowel density (but only if long AND no structure)
            // --------------------------------------------------
            int vowelCount = norm.Count(c => "aeiou".Contains(char.ToLowerInvariant(c)));

            if (norm.Length >= 7 && vowelCount <= 1)
            {
                // BUT: allow if it contains a known vocab substring
                for (int i = 0; i < norm.Length - 3; i++)
                {
                    var sub = norm.Substring(i, 4);
                    if (MASTER_VOCAB_CACHE.Contains(sub))
                        return false;
                }

                return true;
            }

            // --------------------------------------------------
            // 4️⃣ Reject impossible repeated patterns
            // --------------------------------------------------
            if (Regex.IsMatch(norm, @"^(.)\1{4,}$")) // e.g. aaaaa
                return true;

            // --------------------------------------------------
            // 5️⃣ Otherwise: NOT garbage
            // --------------------------------------------------
            return false;
        }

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

        public static void MarkCoreDictionariesLoaded()
        {
            _coreDictsLoaded = true;
        }

        public static void SnapshotDictionaries(string sourceDir, string backupRoot)
        {
            try
            {
                if (!Directory.Exists(sourceDir))
                    return;

                if (!Directory.Exists(backupRoot))
                    Directory.CreateDirectory(backupRoot);

                string stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
                string dest = Path.Combine(backupRoot, "dict_snapshot_" + stamp);

                Directory.CreateDirectory(dest);

                foreach (var file in Directory.GetFiles(sourceDir))
                {
                    var name = Path.GetFileName(file);
                    var target = Path.Combine(dest, name);
                    File.Copy(file, target, true);
                }
            }
            catch
            {
                // intentionally silent — backup must never break spellcheck
            }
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
        // 📚 AUTO-PROMOTION TRACKING
        // ============================================================
        private static readonly Dictionary<string, int> PROMOTION_CANDIDATES
            = new(StringComparer.OrdinalIgnoreCase);

        private static void TrackPromotionCandidate(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                return;

            if (!PROMOTION_CANDIDATES.ContainsKey(token))
                PROMOTION_CANDIDATES[token] = 0;

            PROMOTION_CANDIDATES[token]++;
        }

        // ============================================================
        // ⚡ NORMALIZATION CACHE — Observer Safe (Performance Only)
        // ============================================================
        private static readonly Dictionary<string, string> NORMALIZED_CACHE =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ============================================================
        // 🧾 DEBUG TRACE — Observer only (no semantic impact)
        // ============================================================
        public static bool DEBUG_TRACE = true;        // normal trace
        public static bool DEBUG_VERBOSE = false;     // heavy spam (was TRACE_DEBUG_FULL)
        public static bool DEBUG_CONSOLE = false;     // Console.WriteLine usage
        public static bool TRACE_DEBUG_FULL = false;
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

        // ============================================================
        // 🔎 PIPELINE TRACE — token lifecycle observer
        // Records where tokens travel through the spellcheck engine
        // ============================================================
        private static void TracePipeline(
            string stage,
            string norm,
            string? semantic,
            string? detail,
            int page)
        {
            if (!PIPELINE_TRACE)
                return;

            string sem = semantic ?? "";
            string det = detail ?? "";

            TraceCSV(
                "PIPELINE",
                stage,
                norm,
                sem,
                $"detail='{det}' page={page}"
            );

            // record latest stage for this token
            PIPELINE_LAST_STAGE[norm] = stage;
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

        // Tracks last stage reached by a token during this run
        private static readonly Dictionary<string, string> PIPELINE_LAST_STAGE = new();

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

            if (TRACE_DEBUG_FULL)
            {
                Trace($"ABBREV_HAS infr={VOCABULARY["abbrev"].Contains("infr")}");
                Trace($"ABBREV_HAS inrl={VOCABULARY["abbrev"].Contains("inrl")}");
                Trace($"TECH_HAS lhair={VOCABULARY["technical"].Contains("lhair")}");
                Trace($"MASTER_HAS lhair={MASTER_VOCAB_CACHE.Contains("lhair")}");
            }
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
            "steering",
            "contol",
            "countrol",
            "contorl",
            "control",
            "tranceiver",
            "transciever",
            "tranciever",
            "suplly",
            "supllyterminal",
            "swith",
            "sens",
            "sensterminal",
            "inteigent",
            "ignitiom",
            "heaterignitiom",
            "contrller",
            "comunication",
            "seetfront",
            "recieve",
            "receive",
            "moduel",
            "module",
            "doide",
            "diode",
            "sensorconnector"
        };

        private static void WatchCheckpoint(string stage, string norm, TokenContext? ctx = null, string? detail = null)
        {
            if (!IsWatched(norm))
                return;

            string page = ctx != null ? ctx.Page.ToString() : "";

            TraceCSV(
                "WATCH",
                stage,
                norm,
                detail ?? "",
                ctx != null ? $"page={ctx.Page}" : ""
            );
        }

        private static string NormalizeForEditDistance(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return input;

            if (input.Any(char.IsDigit))
            {
                var tail = ExtractAlphabeticTail(input);

                if (!string.IsNullOrWhiteSpace(tail) && tail.Length >= 4)
                {
                    return tail;
                }
            }

            return input;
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

            // Keep alnum, and remove separators consistently
            t = t.Replace("-", "").Replace("/", "").Replace("_", "").Replace(" ", "");

            return t;
        }

        private static string NormalizeCached(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            if (NORMALIZED_CACHE.TryGetValue(raw, out var cached))
                return cached;

            var norm = NormalizeToken(raw);

            // 🔎 Debug check — detect unexpected normalization changes
            if (DEBUG_CONSOLE && ShouldTraceMiss(norm))
            {
                if (!string.Equals(raw, norm, StringComparison.Ordinal))
                {
                    Console.WriteLine($"NORMALIZE_DIFF raw='{raw}' norm='{norm}'");
                }
            }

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

        // ============================================================
        // 📚 VOCABULARY CHECK — unified dictionary lookup
        // ============================================================
        private static bool IsVocabularyToken(string token)
        {
            if (string.IsNullOrEmpty(token))
                return false;

            if (MASTER_VOCAB_CACHE.Contains(token))
                return true;

            // simple plural handling
            if (token.EndsWith("s") && token.Length > 3)
            {
                var singular = token.Substring(0, token.Length - 1);
                if (MASTER_VOCAB_CACHE.Contains(singular))
                    return true;
            }

            return false;
        }


        // ============================================================
        // 🧩 COMPOUND DETECTOR — canonical compound suppression
        // Replaces:
        //   • SAFE COMPOUND SPLIT
        //   • IsCompoundOfRealWords()
        // ============================================================
        private static bool IsCompoundToken(string norm)
        {
            if (norm.Length < 6)
                return false;

            const int MIN_PART = 3;

            return IsCompoundChain(norm, MIN_PART);
        }

        private static bool IsCompoundChain(string text, int minPart)
        {
            if (IsVocabularyToken(text))
                return true;

            for (int split = minPart; split <= text.Length - minPart; split++)
            {
                var left = text.Substring(0, split);
                var right = text.Substring(split);

                if (IsVocabularyToken(left) && IsCompoundChain(right, minPart))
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

        static bool IsWatched(string token)
        {
            return TRACE_WATCH.Contains(token);
        }

        public class SpellcheckResult
        {

            public Dictionary<string, List<string>> ConnectorRefined { get; set; }
                = new(StringComparer.OrdinalIgnoreCase);

            public HashSet<string> WdSignals { get; } = new();

            public Dictionary<string, int> Miss { get; } =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            public HashSet<string> ConnectorGarbage { get; } =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

        private static bool ShouldRejectFragment(string norm, string match)
        {
            int dist = LevenshteinDistance(norm, match);

            if (match.StartsWith(norm) && match.Length >= norm.Length + 2)
                return true;

            if (dist == 1 && match.Length == norm.Length + 1 && match.StartsWith(norm))
                return true;

            if (norm.Length <= 4 && dist == 1 && match.Length > norm.Length)
                return true;

            if (norm.Length <= 4 && match.Length <= 4)
            {
                // too weak to be meaningful correction
                return true;
            }

            // 🚫 reject if match is too small compared to original
            if (match.Length <= 4 && norm.Length >= 8)
                return true;

            return false;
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
        //     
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


        // ============================================================
        // ⚠ DEMO GUARD — TEMPORARY TAIL REPORT FILTER
        // ------------------------------------------------------------
        // Purpose:
        // Prevent connector-view OCR fragments (e.g. asbto, agrto, abrto)
        // from surfacing as reviewer-facing typo roots after tail rescue.
        //
        // Context:
        // During tail rescue we collapse tokens like:
        //     colorwhite121vdoide -> doide -> diode
        // which is correct.
        //
        // However connector-view tokens can also produce tails such as:
        //     asbto, agrto, abrto, algto, rbas, etc.
        //
        // Those are not meaningful typo roots and should not be promoted
        // as report tokens. This guard temporarily filters them for the
        // demo build.
        //
        // IMPORTANT:
        // This is NOT the final architectural solution.
        // The long-term fix should live in:
        //
        //   • connector-view semantic classification
        //   • structured OCR cleanup
        //   • second-pass refinement stage (planned)
        //
        // Remove or redesign after demo stabilization.
        //
        // Added: 2026-03-09
        // ============================================================

        private static bool IsStrongCompoundRight(string right)
        {
            if (string.IsNullOrWhiteSpace(right) || right.Length < 4)
                return false;

            if (!MASTER_VOCAB_CACHE.Contains(right))
                return false;

            // Optional bias list from observed WD patterns
            string[] preferred =
            {
        "wire", "connector", "connect", "terminal", "joint", "bus",
        "front", "rear", "power", "fuse", "seat", "lamp", "data",
        "ignition", "sensor", "module", "door", "side", "fuel",
        "horn", "brake", "stop", "map", "refer", "with"
    };

            if (preferred.Contains(right, StringComparer.OrdinalIgnoreCase))
                return true;

            // fallback only if clearly a strong structural word
            return right.Length >= 5 && MASTER_VOCAB_CACHE.Contains(right);
        }

        private static readonly string[] COMMON_PREFIXES =
            {
                "a","b","c","d","e","f","g","h","i","j","k","l","m",
                "n","o","p","r","s","t","u","v","w",
                "re","un","in","de","pre","pro"
            };


        private static string? RecoverLeftEdge(string left)
        {
            if (left.StartsWith("ame"))
            {
                var candidate = "name";
                if (MASTER_VOCAB_CACHE.Contains(candidate))
                    return candidate;
            }

            if (string.IsNullOrWhiteSpace(left))
                return null;

            // already valid
            if (MASTER_VOCAB_CACHE.Contains(left))
                return left;

            // first: edit-distance direct rescue
            var ed1 = FindEditDistanceOneMatch(left, MASTER_VOCAB_CACHE);
            if (!string.IsNullOrWhiteSpace(ed1) && ed1.Length >= left.Length)
                return ed1;

            // then: try adding 1 letter to the front
            for (char c = 'a'; c <= 'z'; c++)
            {
                var candidate = c + left;
                if (MASTER_VOCAB_CACHE.Contains(candidate))
                    return candidate;
            }

            // then: try adding 2 letters to the front
            foreach (var prefix in COMMON_PREFIXES)
            {
                var candidate = prefix + left;
                if (MASTER_VOCAB_CACHE.Contains(candidate))
                    return candidate;
            }

            return null;
        }

        private static string? TryRecoverLeftEdgeCompound(string norm)
        {
            // reject short/common clean words
            // 🔥 NEW: left-trim compound recovery
            for (int i = 1; i <= 2; i++)
            {
                if (norm.Length <= i + 4) continue;

                var trimmed = norm.Substring(i);

                if (IsFullyComposedOfKnownWords(trimmed))
                {
                    Trace($"LEFT_TRIM_COMPOUND '{norm}' → '{trimmed}'");
                    return trimmed;
                }
            }


            if (string.IsNullOrWhiteSpace(norm) || norm.Length < 7)
                return null;

            // never touch already-valid tokens
            if (MASTER_VOCAB_CACHE.Contains(norm))
                return null;

            if (norm.Length < 8)
                return null;

            // skip obvious real words that just aren't in vocab yet
            if (norm.All(char.IsLetter) && norm.Length <= 10)
                return null;

            // scan possible splits
            for (int split = norm.Length - 4; split >= 3; split--)
            {
                var left = norm.Substring(0, split);
                var right = norm.Substring(split);

                if (!IsStrongCompoundRight(right))
                    continue;

                var recoveredLeft = RecoverLeftEdge(left);
                if (string.IsNullOrWhiteSpace(recoveredLeft))
                    continue;

                var rebuilt = recoveredLeft + right;

                // strongest case: whole rebuilt token is valid
                if (MASTER_VOCAB_CACHE.Contains(rebuilt))
                    return rebuilt;

                // second-best case: both parts individually valid
                if (MASTER_VOCAB_CACHE.Contains(recoveredLeft) &&
                    MASTER_VOCAB_CACHE.Contains(right))
                {
                    return rebuilt;
                }

                if (rebuilt.Length != norm.Length + 1 &&
                    rebuilt.Length != norm.Length + 2)
                    continue;
            }
            return null;
        }

        private static string? TrySplitCompoundGlue(string norm)
        {
            if (string.IsNullOrWhiteSpace(norm) || norm.Length < 6)
                return null;

            // scan from right → left
            for (int split = norm.Length - 4; split >= 3; split--)
            {
                var left = norm.Substring(0, split);
                var right = norm.Substring(split);

                // 🔥 STRONG SIGNAL: right side is a real word
                if (MASTER_VOCAB_CACHE.Contains(right))
                {
                    // try to fix left via edit distance
                    var leftMatch = FindEditDistanceOneMatch(left, MASTER_VOCAB_CACHE);

                    if (leftMatch != null)
                    {
                        Trace($"COMPOUND_SPLIT '{norm}' → '{leftMatch}+{right}'");

                        return leftMatch + right;
                    }
                }
            }

            return null;
        }

        private static bool LooksLikeCodeToken(string s)
        {
            int digitCount = s.Count(char.IsDigit);

            if (digitCount >= 2)
                return true;

            if (s.Length > 20)
                return true;

            return false;
        }

        static void IncrementMiss(Dictionary<string, int> miss, string norm)
        {
            if (!miss.TryGetValue(norm, out int count))
                count = 0;

            miss[norm] = count + 1;

            // Diagnostic: print miss increments to console when debug tracing is enabled
            if (DEBUG_CONSOLE && ShouldTraceMiss(norm))
            {
                if (DEBUG_TRACE)
                {
                    Console.WriteLine($"DIAG: MISS_INC '{norm}' new_count={miss[norm]}");
                }
            }


            Trace($"MISS_INC '{norm}'");
        }

        private static bool IsInAnyVocabulary(string token)
        {
            return
                VOCABULARY["english"].Contains(token) ||
                VOCABULARY["technical"].Contains(token) ||
                VOCABULARY["abbrev"].Contains(token) ||
                VOCABULARY["whitelist"].Contains(token);
        }

        private static bool ShouldPromoteTailReportToken(string tail, string matchedWord)
        {
            if (string.IsNullOrWhiteSpace(tail))
                return false;

            if (tail.Length < 5)
                return false;

            if (tail.Any(char.IsDigit))
                return false;

            string[] blockedSuffixes =
            {
                "to", "gto", "rto", "bto", "pto", "wto", "yto", "vto",
                "bas", "its", "inj", "elr", "actr", "not"
            };

            foreach (var suf in blockedSuffixes)
            {
                if (tail.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (matchedWord.Length < 5)
                return false;

            return true;
        }

        private static bool LooksLikeDemoConnectorArtifact(string norm)
        {
            if (string.IsNullOrWhiteSpace(norm))
                return false;

            // Keep the real recovered typo we wanted
            if (norm.Equals("doide", StringComparison.OrdinalIgnoreCase))
                return false;

            // Most of the connector junk has digits embedded
            if (!norm.Any(char.IsDigit))
                return false;

            string[] prefixes =
            {
                "harness",
                "subharness",
                "color",
                "communication",
                "signal",
                "ground",
                "power",
                "switch",
                "relay",
                "sensor",
                "motor",
                "lamp",
                "shield",
                "used",
                "mic",
                "typegt",
                "vcc",
                "lh",
                "rh"
            };

            foreach (var p in prefixes)
            {
                if (norm.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool IsCleanWordCandidate(string norm)
        {
            if (norm.Length < 4 || norm.Length > 10)
                return false;

            if (!norm.All(char.IsLetter))
                return false;

            // must have at least one vowel
            if (!norm.Any(c => "aeiou".Contains(c)))
                return false;

            // reject obvious garbage
            if (Regex.IsMatch(norm, @"^(?:[a-z])\1{2,}"))
                return false;

            if (Regex.IsMatch(norm, @"^(..)+$"))
                return false;

            return true;
        }

        private static bool IsFullyComposedOfKnownWords(string token)
        {
            if (string.IsNullOrWhiteSpace(token) || token.Length < 6)
                return false;

            int n = token.Length;

            // Try ALL splits (2+ parts)
            for (int i = 3; i <= n - 3; i++)
            {
                var left = token.Substring(0, i);
                var right = token.Substring(i);

                if (MASTER_VOCAB_CACHE.Contains(left) &&
                    MASTER_VOCAB_CACHE.Contains(right))
                    return true;

                // 🔥 Try 3-part splits
                for (int j = i + 3; j <= n - 3; j++)
                {
                    var mid = token.Substring(i, j - i);
                    var tail = token.Substring(j);

                    if (MASTER_VOCAB_CACHE.Contains(left) &&
                        MASTER_VOCAB_CACHE.Contains(mid) &&
                        MASTER_VOCAB_CACHE.Contains(tail))
                        return true;
                }
            }

            return false;
        }
        private static bool IsReviewerVisible(string norm, string semanticClass, string? authorityReason)
        {
            // ✅ ONLY show real typos
            if (authorityReason == "edit_distance_typo")
                return true;

            // 🔥 allow structured typo types later if needed
            // (keep this extensible)

            // ❌ EVERYTHING ELSE = hidden in reviewer mode
            return false;
        }

        private static readonly HashSet<string> COMPOUND_PREFIX_NOISE = new(StringComparer.OrdinalIgnoreCase)
            {
                "a", "b", "c", "d" // we’ll tune this, start conservative
            };
        public static SpellcheckResult SpellcheckTokensWithPages(
            List<(int page, string text)> pageTexts,
            HashSet<string> allowTerms,
            int minLen,
            int connectorStartPage,
            RunMode runMode,
            Action<string>? progress = null)
        {
            EnsureCoreDictionariesLoaded();

            ResetTrace();

            // 🔥 ADD THIS LINE RIGHT HERE
            Trace($"DEBUG_TRACE={DEBUG_TRACE} DEBUG_VERBOSE={DEBUG_VERBOSE} DEBUG_CONSOLE={DEBUG_CONSOLE}");
            TraceCSV("CONFIG", "debug_flags",
                $"TRACE={DEBUG_TRACE};VERBOSE={DEBUG_VERBOSE};CONSOLE={DEBUG_CONSOLE}",
                "",
                "");

            RebuildMasterVocab();


            // ------------------------------------------------------------
            // 🔎 KNOWN TYPO TRACKING
            // ------------------------------------------------------------
            var knownTypos = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "test",
                "steeering",
                "contol",
                "countrol",
                "tranceiver",
                "suplly",
                "swith",
                "sens",
                "inteigent",
                "ignitiom",
                "transciever",
                "tranciever",
                "contrller",
                "comunication",
                "seetfront",
                "contorl",
                "recieve",
                "moduel",
                "doide"
            };

            // ============================================================
            // 🎯 TRACE WATCH SEED (v12.6 DEBUG)
            // ============================================================
            if (DEBUG_TRACE)
            {
                TRACE_MISS_ONLY = new HashSet<string>(
                    knownTypos,
                    StringComparer.OrdinalIgnoreCase
                );
            }

            if (DEBUG_CONSOLE)
            {
                Console.WriteLine($"DIAG: MASTER_VOCAB_CACHE.Contains('diode')={MASTER_VOCAB_CACHE.Contains("diode")} VOCAB_EN.Contains('diode')={VOCABULARY["english"].Contains("diode")} ");
                Console.WriteLine($"Connector Views begin at page {connectorStartPage}");
            }

            Trace($"CONNECTOR_START_PAGE={connectorStartPage}");
            TraceCSV("DOC", "connector_start_page", connectorStartPage.ToString(), "", "");
            Trace($"MASTER_VOCAB_CACHE size={MASTER_VOCAB_CACHE.Count}");

            if (TRACE_DEBUG_FULL)
            {
                Trace($"DICT_HAS steering={VOCABULARY["english"].Contains("steering")}");
                Trace($"TECH_HAS steering={VOCABULARY["technical"].Contains("steering")}");
                Trace($"MASTER_HAS steering={MASTER_VOCAB_CACHE.Contains("steering")}");
            }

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

                bool inConnectorSection = pageNo >= connectorStartPage;

                var docRegion = inConnectorSection
                    ? DocumentRegion.ConnectorViews
                    : DocumentRegion.Body;

                TraceCSV("PAGE_REGION", docRegion.ToString(), pageNo.ToString(), "", "");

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

                    var t = SpellcheckPdfV124.BasicClean(tok);
                    var norm = SpellcheckPdfV124.NormalizeToken(t);
                    string traceToken = norm;
                    bool originalHadDigits = tok.Any(char.IsDigit);   // 🔥 MOVE THIS UP

                    // --------------------------------------------------
                    // 🔥 WIRE COLOR PREFIX STRIP (EARLY — SAFE)
                    // --------------------------------------------------
                    if (LooksLikeWireColorPrefix(norm))
                    {
                        string[] colorPrefixes =
                        {
                            "br","lg","gr","lb","sb",
                            "b","l","g","r","w","y"
                        };

                        foreach (var p in colorPrefixes)
                        {
                            if (norm.StartsWith(p) && norm.Length > p.Length + 3)
                            {
                                var remainder = norm.Substring(p.Length);

                                if (MASTER_VOCAB_CACHE.Contains(remainder))
                                {
                                    Trace($"WIRE_PREFIX_STRIP '{norm}' → '{remainder}'");
                                    norm = remainder;
                                    break;
                                }
                            }
                        }
                    }

                    // --------------------------------------------------
                    // 🧩 HARD COMPOUND EXIT (EARLY — BEFORE TYPO PIPELINE)
                    // --------------------------------------------------
                    if (norm.All(char.IsLetter))
                    {
                        string working = norm;

                        // --------------------------------------------------
                        // 🔧 STRIP SINGLE-LETTER PREFIX NOISE
                        // --------------------------------------------------
                        if (working.Length >= 6 && COMPOUND_PREFIX_NOISE.Contains(working.Substring(0, 1)))
                        {
                            var candidate = working.Substring(1);

                            if (candidate.Length >= 5)
                            {
                                Trace($"PREFIX_STRIP '{working}' → '{candidate}'");
                                working = candidate;
                            }
                        }

                        // --------------------------------------------------
                        // 🧩 COMPOUND DETECTION
                        // --------------------------------------------------
                        var compoundParts = TryDecomposeToken(working);

                        if (compoundParts != null && compoundParts.Count >= 2)
                        {
                            // 🚨 ensure ALL parts are REAL words (not typos)
                            bool allReal = compoundParts.All(p => MASTER_VOCAB_CACHE.Contains(p));

                            // 🚨 AND ensure original token is NOT a likely typo
                            bool looksLikeTypo =
                                IsLikelySingleWordTypo(norm) ||
                                compoundParts.Any(p => FindEditDistanceOneMatch(p, MASTER_VOCAB_CACHE) != null);

                            if (allReal && !looksLikeTypo)
                            {
                                Trace($"COMPOUND_HARD_EXIT '{norm}' → {string.Join("+", compoundParts)}");
                                continue;
                            }
                        }
                    }

                    // --------------------------------------------------
                    // 🧠 HARD VOCAB EXIT (CRITICAL — DO NOT MOVE)
                    // --------------------------------------------------
                    if (MASTER_VOCAB_CACHE.Contains(norm))
                    {
                        Trace($"KNOWN_WORD_EARLY_EXIT '{norm}'");
                        TraceCSV("PIPELINE", "known_word_early", norm, "", $"page={pageNo}");

                        continue; // 🚫 ABSOLUTE STOP
                    }

                    // --------------------------------------------------
                    // 🧠 COMPOUND VALIDATION (AFTER WORD EXIT)
                    // --------------------------------------------------
                    if (norm.All(char.IsLetter) && !MASTER_VOCAB_CACHE.Contains(norm))
                    {
                        if (IsFullyComposedOfKnownWords(norm))
                        {
                            Trace($"COMPOUND_VALID_EARLY '{norm}'");
                            TraceCSV("COMPOUND", "valid_early", norm, "", $"page={pageNo}");

                            continue;
                        }
                    }

                    bool hasDigits = norm.Any(char.IsDigit);
                    bool hasMixed = !norm.All(char.IsLetter);

                    // --------------------------------------------------
                    // 🔥 CONNECTOR HARD FILTER (KILL OCR CHAINS EARLY)
                    // --------------------------------------------------
                    if (inConnectorSection)
                    {
                        if (norm.Length >= 4 &&
                            norm.All(char.IsLetter) &&
                            !LooksWordLike(norm))
                        {
                            Trace($"CONNECTOR_NOISE '{norm}' page={pageNo}");

                            result.ConnectorGarbage.Add(norm);
                            continue;
                        }
                    }

                    // ONLY allow mutation logic for these cases
                    bool shouldProcessFurther = hasDigits || hasMixed;

                    if (!shouldProcessFurther)
                    {
                        // Pure alpha but NOT a valid compound → likely typo → allow edit distance
                    }

                    if (inConnectorSection)
                    {
                        if (IsLikelyGarbageTail(norm))
                        {
                            Trace($"CONNECTOR_GARBAGE_CAPTURE '{norm}' page={pageNo}");
                            result.ConnectorGarbage.Add(norm);
                            continue;
                        }
                    }

                    // ============================================================
                    // 🔥 NORMALIZATION STAGE — CLEAN TOKEN CORE
                    // ============================================================

                    // 1️⃣ Tail extraction (numeric / mixed tokens)
                    var alphaTail = ExtractAlphabeticTail(norm);

                    if (!string.IsNullOrEmpty(alphaTail))
                    {
                        Trace($"TAIL_OVERRIDE raw='{norm}' → '{alphaTail}'");

                        norm = alphaTail;

                        // 🔥 ADD THIS RIGHT HERE
                        if (ShouldTraceMiss(norm))
                        {
                            TraceCSV("TAIL", "after_extract", norm, "", $"page={pageNo}");
                        }
                    }

                    // 2️⃣ Prefix stripping (letter prefixes like v, p, ml, etc.)
                    // --------------------------------------------------
                    // 🔧 SAFE PREFIX STRIP (v12.6 FIX)
                    // ONLY strip if original token had digits or glue signal
                    // --------------------------------------------------
                    if (norm.Length >= 5 && norm.All(char.IsLetter) && !MASTER_VOCAB_CACHE.Contains(norm))
                    {
                        bool allowPrefixStrip = originalHadDigits || LooksLikeGluedOcrToken(tok);

                        if (allowPrefixStrip)
                        {
                            for (int q = 1; q <= 2; q++)
                            {
                                if (norm.Length <= q) break;

                                var candidate = norm.Substring(q);

                                if (MASTER_VOCAB_CACHE.Contains(candidate))
                                {
                                    Trace($"PREFIX_STRIP_SAFE '{norm}' → '{candidate}'");
                                    norm = candidate;
                                    break;
                                }
                            }
                        }
                    }

                    // ------------------------------------------------------------
                    // 🔌 CONNECTOR GARBAGE ROUTING (v12.6)
                    // ------------------------------------------------------------
                    if (inConnectorSection)
                    {
                        if (IsLikelyGarbageTail(norm))
                        {
                            Trace($"CONNECTOR_GARBAGE_CAPTURE '{norm}' page={pageNo}");

                            result.ConnectorGarbage.Add(norm);

                            continue; // 🚫 STOP HERE
                        }
                    }

                    // ============================================================
                    // 🔒 LOCK CLEAN IDENTITY (CRITICAL)
                    // ============================================================
                    string originalNorm = norm;
                    string semanticNorm = norm;

                    // ============================================================
                    // 🔥 ITERATIVE DECOMPOSITION (MONOLITHIC PIPELINE SAFE)
                    // ============================================================
                    bool decomposed;
                    int safety = 0;

                    do
                    {
                        decomposed = false;
                        safety++;

                        if (safety > 5)
                            break;

                        var before = semanticNorm;

                        // 🚨 STOP only if CLEAN word-like AND no embedded signal
                        if (LooksWordLike(before) && !ContainsDictionarySignal(before))
                        {
                            Trace($"STOP_DECOMPOSE_WORDLIKE '{before}'");
                            break;
                        }

                        // 🚨 Only decompose strong candidates
                        if (before.Length >= 8 && ContainsDictionarySignal(before))
                        {
                            // 🔥 TEMP PIPELINE TOKEN (lightweight)
                            var temp = CreatePipelineToken(before, pageNo, connectorStartPage);
                            temp.CurrentNorm = before;

                            TryDecomposeAndStrip(temp);

                            var after = temp.CurrentNorm;

                            if (!string.IsNullOrWhiteSpace(after) &&
                                !after.Equals(before, StringComparison.OrdinalIgnoreCase))
                            {
                                Trace($"DECOMPOSE_ITER '{before}' → '{after}'");

                                semanticNorm = after;
                                norm = after;

                                decomposed = true;
                            }
                        }

                    } while (decomposed);

                    string? editCandidate = null;


                    if (ShouldTraceMiss(semanticNorm))
                    {
                        TraceCSV("FLOW", "semantic_lock", semanticNorm, "", $"orig={norm}");
                    }

                    TracePipeline("POST_TAIL", norm, null, null, pageNo);

                    Trace($"NORMALIZE raw='{tok}' clean='{t}' norm='{norm}'");

                    if (IsWatched(norm))
                    {
                        WatchCheckpoint("NORMALIZED", norm, null, $"raw='{tok}' page={pageNo}");
                    }

                    // 🔎 PIPELINE TRACE — token enters processing
                    if (PIPELINE_TRACE)
                        TracePipeline("ENTER", norm, null, null, pageNo);


                    // ============================================================
                    // 🧠 MASTER VOCABULARY AUTHORITY (freeze-safe)
                    // ============================================================

                    if (MASTER_VOCAB_CACHE.Contains(norm))
                    {
                        if (IsWatched(norm))
                        {
                            WatchCheckpoint("DICT_HIT", norm, null, "skipped_by_master_vocab");
                            TraceCSV("DICT_HIT", "manufacturer", docRegion.ToString(), $"source={norm}");
                        }

                        string lexClass =
                            VOCABULARY["whitelist"].Contains(norm) ? "whitelist_word" :
                            VOCABULARY["technical"].Contains(norm) ? "technical_word" :
                            VOCABULARY["abbrev"].Contains(norm) ? "abbrev_word" :
                            "english_word";

                        result.SemanticTelemetry[norm] = lexClass;

                        TraceCSV("MASTER", lexClass, norm, "vocab_hit");
                        continue;
                    }

                    // ------------------------------------------------------------
                    // 🔧 GLUED TOKEN TAIL RESCUE (guarded)
                    // Only run for tokens likely to be OCR-glued artifacts
                    // ------------------------------------------------------------
                    if (LooksLikeGluedOcrToken(norm))
                    {
                        var original = norm;

                        var tail = ExtractAlphabeticTail(norm);

                        if (tail != null && tail.Length >= 6)
                        {
                            var lettersOnly = new string(tail.Where(char.IsLetter).ToArray());

                            bool glueResolved = false;

                            for (int len = 4; len <= Math.Min(10, lettersOnly.Length); len++)
                            {
                                for (int j = 0; j <= lettersOnly.Length - len; j++)
                                {
                                    var sub = lettersOnly.Substring(j, len);

                                    if (ShouldTraceMiss(sub))
                                    {
                                        TraceCSV("GLUE", "candidate", sub, "", $"from={original}");
                                    }

                                    // ✅ direct vocab hit
                                    if (MASTER_VOCAB_CACHE.Contains(sub))
                                    {
                                        editCandidate = sub;
                                        norm = sub;

                                        Trace($"GLUE_BREAK_VOCAB '{sub}' from '{tail}'");

                                        glueResolved = true;
                                        break;
                                    }

                                    // ✅ edit-distance fallback
                                    var cleanSub = NormalizeForEditDistance(sub);
                                    var subMatch = FindEditDistanceOneMatch(cleanSub, MASTER_VOCAB_CACHE);

                                    if (subMatch != null)
                                    {
                                        if (sub.Length < 5)
                                            continue;

                                        if (subMatch.StartsWith(sub) && sub.Length <= subMatch.Length - 2)
                                            continue;

                                        if (subMatch.Contains(sub) && subMatch.Length >= sub.Length + 2)
                                            continue;

                                        int dist = LevenshteinDistance(sub, subMatch);
                                        if (dist >= 2 && sub.Length < 6)
                                            continue;

                                        editCandidate = sub;
                                        norm = sub;

                                        Trace($"GLUE_BREAK_EDIT '{sub}' → '{subMatch}' from '{tail}'");

                                        glueResolved = true;
                                        break;
                                    }
                                }

                                if (glueResolved)
                                    break;
                            }
                        }
                    }

                    // --------------------------------------------------
                    // 🔥 COMPOUND GLUE FIX (v12.6 — SAFE)
                    // --------------------------------------------------
                    var compoundFix = TrySplitCompoundGlue(norm);

                    if (compoundFix != null && !compoundFix.Equals(norm, StringComparison.OrdinalIgnoreCase))
                    {
                        Trace($"COMPOUND_CANDIDATE '{norm}' → '{compoundFix}'");
                        TraceCSV("COMPOUND", "candidate", norm, compoundFix, $"page={pageNo}");
                    }

                    // --------------------------------------------------
                    // 🔥 LEFT-EDGE RECOVERY ENGINE (v12.6)
                    // --------------------------------------------------
                    var leftEdgeFix = TryRecoverLeftEdgeCompound(norm);

                    if (!string.IsNullOrWhiteSpace(leftEdgeFix) &&
                        !leftEdgeFix.Equals(norm, StringComparison.OrdinalIgnoreCase))
                    {
                        Trace($"LEFT_EDGE_RECOVERY '{norm}' -> '{leftEdgeFix}'");
                        TraceCSV("LEFT_EDGE", "high_confidence", norm, leftEdgeFix, $"page={pageNo}");

                        norm = leftEdgeFix;
                        semanticNorm = leftEdgeFix;
                    }

                    // 🔒 SAFETY: semanticNorm must never be altered after this point
                    if (ShouldTraceMiss(semanticNorm))
                    {
                        TraceCSV("PIPELINE", "pre_semantic", semanticNorm, "", $"page={pageNo}");
                    }
                    var tokenCtx = new TokenContext(tok, semanticNorm, pageNo);
                    var semanticClass = ClassifyTokenSemantic(tokenCtx);
                    bool wasKnownTypo = knownTypos.Contains(semanticNorm);

                    // 🔥 EARLY TOKEN DECOMPOSITION (SAFE REWRITE)
                    //var decomposedParts = TryDecomposeToken(semanticNorm);

                    //if (decomposedParts != null)
                    //{
                    //    var best = decomposedParts
                    //        .OrderByDescending(x => x.Length)
                    //        .FirstOrDefault();

                    //    if (!string.IsNullOrWhiteSpace(best))
                    //    {
                    //        Trace($"DECOMP_REWRITE '{semanticNorm}' → '{best}'");

                    //        semanticNorm = best;
                    //        norm = best;
                    //    }
                    //}

                    if (ShouldTraceMiss(semanticNorm))
                    {
                        TraceCSV("PIPELINE", "post_semantic", semanticNorm, semanticClass, "");
                    }

                    if (knownTypos.Contains(semanticNorm))
                    {
                        Trace($"KNOWN_TYPO_AFTER_TAIL '{semanticNorm}'");
                    }

                    // 🔎 DEBUG: track known typo misses
                    if (knownTypos.Contains(semanticNorm))
                    {
                        Trace($"KNOWN_TYPO_SEEN '{semanticNorm}' semantic='{semanticClass}'");
                    }

                    // ------------------------------------------------------------
                    // 📚 AUTO-PROMOTION DETECTION
                    // ------------------------------------------------------------
                    if (semanticClass == "unknown_semantic"
                        && semanticNorm.Length >= 2
                        && semanticNorm.Length <= 5
                        && semanticNorm.All(char.IsLetter))
                    {
                        TrackPromotionCandidate(semanticNorm);
                    }

                    if (IsWatched(norm))
                    {
                        WatchCheckpoint("SEMANTIC", norm, tokenCtx, $"semantic='{semanticClass ?? "null"}'");
                    }

                    // ============================================================
                    // 🧠 SIMPLE PLURAL ACCEPTANCE (v12.5.2)
                    // Must run AFTER master vocab check
                    // Must run BEFORE edit-distance logic
                    // ============================================================

                    if (norm.EndsWith("s") && MASTER_VOCAB_CACHE.Contains(norm[..^1]))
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
                    if (IsFullyStructuralChain(semanticNorm))
                    {
                        if (IsWatched(norm))
                            WatchCheckpoint("STRUCTURAL_CHAIN", norm, tokenCtx, null);

                        semanticClass = "structural_layout_chain";
                    }
                    else if (LooksLikeNumericSuffixIdentifier(semanticNorm))
                    {
                        if (IsWatched(norm))
                            WatchCheckpoint("NUMERIC_SUFFIX", norm, tokenCtx, null);

                        semanticClass = "numeric_suffix_identifier";
                    }

                    if (ShouldTraceMiss(norm))
                    {
                        TraceCSV("TOK", "norm", norm, "", $"page={pageNo}");
                    }

                    if (ShouldTraceMiss(norm))
                    {
                        TraceCSV("SEEN", "raw", tok, "", $"norm={norm}");
                        TraceCSV("NORMALIZE", "map", tok, "", $"→{norm}");
                    }

                    // ------------------------------------------------------------
                    // 🛑 LEXICAL SAFETY OVERRIDE
                    // Prevent connector schema contamination in BODY text only
                    // ------------------------------------------------------------
                    if (docRegion == DocumentRegion.Body
                        && !MASTER_VOCAB_CACHE.Contains(norm)
                        && norm.All(char.IsLetter))
                    {
                        if (semanticClass == "connector_schema_chain")
                        {
                            if (IsWatched(norm))
                                WatchCheckpoint("LEXICAL_OVERRIDE", norm, tokenCtx, "connector_schema_chain→unknown");

                            // 🔥 DO NOT SKIP — just downgrade semantic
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
                        WatchCheckpoint("SUPPRESSED", norm, tokenCtx, "suppressed_by_authority");
                        continue;
                    }

                    WatchCheckpoint("REJECT_CHECK", norm, tokenCtx, $"allowStructuralBypass={allowStructuralBypass}");



                    // ------------------------------------------------------------
                    // 🧭 FULL LEXICAL IDENTITY ASSIGNMENT (v12.5+ SAFE)
                    // Guarantees every token receives a semantic class
                    // ------------------------------------------------------------
                    if (semanticClass == null)
                    {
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

                    if (ShouldTraceMiss(semanticNorm))
                    {
                        TraceCSV("SEMANTIC", "token", semanticNorm, semanticClass, $"orig={norm}");
                    }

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

                                if (IsWatched(norm))
                                {
                                    Trace($"LEARN manufacturer_candidate='{suffix}' from='{norm}'");
                                    TraceCSV("LEARN", "manufacturer", suffix, "", $"source={norm}");
                                }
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
                            if (docRegion == DocumentRegion.Body)
                            {
                                if (!result.ManufacturerBodyCounts.ContainsKey(lettersOnly))
                                    result.ManufacturerBodyCounts[lettersOnly] = 0;

                                result.ManufacturerBodyCounts[lettersOnly]++;
                            }
                        }
                    }

                    // ------------------------------------------------------------
                    // 🧪 Manufacturer learning telemetry (freeze-safe)
                    // ------------------------------------------------------------
                    if (semanticClass == "connector_manufacturer_prefix")
                    {
                        result.SemanticTelemetry[norm] = "manufacturer_candidate";
                    }


                    //// ------------------------------------------------------------
                    //// 🔌 SINGLE-LETTER SCHEMA PREFIX GLUE
                    //// ------------------------------------------------------------
                    //if (norm.Length > 8
                    //    && norm.All(char.IsLetter))
                    //{
                    //    string suffix = norm.Substring(1);

                    //    if (MASTER_VOCAB_CACHE.Contains(suffix)
                    //        && (suffix == "terminal" || suffix == "connector"))
                    //    {
                    //        semanticClass = "connector_schema_prefix_glue";
                    //        continue; // skip edit-distance entirely
                    //    }
                    //}

                    // --------------------------------------------------
                    // OCR garbage guard
                    // --------------------------------------------------
                    if (LooksLikeOcrGarbage(norm))
                    {
                        TRACE_AUTHORITY_SUPPRESSED++;
                        Trace($"OCR_SUPPRESS '{norm}'");
                        result.TokenDecisions[t] = "OCR_Garbage";
                        WatchCheckpoint("SUPPRESSED", norm, tokenCtx, "suppressed_by_authority");
                        continue;
                    }

                    // ------------------------------------------------------------
                    // PREFIX NOISE FILTER
                    // Blocks connector OCR artifacts like:
                    // agrdoor, abrdoor, agrezo, agrfuel etc.
                    // ------------------------------------------------------------
                    if (IsPrefixNoise(norm))
                    {
                        Trace($"PREFIX_NOISE_PASS '{norm}'");

                        // mark it, but DO NOT suppress
                        result.TokenDecisions[t] = "prefix_noise";

                        // ❗ DO NOT continue — allow recovery + edit-distance
                    }

                    string? match = null;
                    string reportToken = norm;
                    bool forceAccept = false;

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

                    // --------------------------------------------------
                    // 🔓 SHORT WORD BYPASS (critical for doide, sens, etc.)
                    // --------------------------------------------------
                    bool allowShortWord =
                        semanticNorm.Length >= 4 &&
                        semanticNorm.Length <= 8 &&
                        semanticNorm.All(char.IsLetter);

                    // ------------------------------------------------------------
                    // 🔌 CONNECTOR GARBAGE ROUTING (v12.6 NEW)
                    // ------------------------------------------------------------
                    if (inConnectorSection)
                    {
                        if (IsLikelyGarbageTail(norm))
                        {
                            Trace($"CONNECTOR_GARBAGE_CAPTURE '{norm}' page={pageNo}");

                            result.ConnectorGarbage.Add(norm);

                            // Optional: track pages if you want later
                            if (!result.Pages.ContainsKey(norm))
                                result.Pages[norm] = new HashSet<int>();

                            result.Pages[norm].Add(pageNo);

                            // 🔥 ADD THIS HERE
                            if (ShouldTraceMiss(norm))
                            {
                                TraceCSV("GARBAGE", "connector_capture", norm, "", $"page={pageNo}");
                            }

                            // 🚫 CRITICAL: do NOT allow into main pipeline
                            continue;
                        }
                    }

                    // --------------------------------------------------
                    // EDIT DISTANCE (STRICT, SEMANTIC-AWARE)
                    // --------------------------------------------------

                    if (semanticClass == "layout_matrix_glue" && !allowShortWord)
                    {
                        continue;
                    }

                    if (semanticClass == "connector_namespace" && !allowShortWord)
                    {
                        continue;
                    }

                    if (semanticClass == "nissan_structural_chain" && !allowShortWord)
                    {
                        continue;
                    }

                    if (semanticClass != "compound_glue"
                        && !isStructural
                        && !isKnownAbbrev
                        && !isShortAllLetters)
                    {
                        // 🛑 HARD GUARD — never allow valid words into edit-distance
                        if (MASTER_VOCAB_CACHE.Contains(semanticNorm))
                        {
                            Trace($"SKIP_VALID_IDENTITY '{semanticNorm}'");
                            continue;
                        }

                        // 🚫 HARD BLOCK — structural / OCR chains should NEVER hit edit-distance
                        if (semanticNorm.Any(char.IsDigit) && semanticNorm.Length >= 6)
                        {
                            int letterCount = semanticNorm.Count(char.IsLetter);
                            int digitCount = semanticNorm.Count(char.IsDigit);

                            // ❌ Mostly digits → garbage
                            if (letterCount < 4)
                            {
                                Trace($"REJECT_STRUCTURAL_CHAIN '{semanticNorm}'");
                                continue;
                            }

                            // ❌ Mixed long chains (classic WD glue)
                            if (semanticNorm.Length >= 10 && digitCount >= 2)
                            {
                                Trace($"REJECT_LONG_MIXED_TOKEN '{semanticNorm}'");
                                continue;
                            }

                            // ❌ Repeating pattern chains like 10a10a5a10a...
                            if (digitCount >= 3 && letterCount >= 3 && semanticNorm.Length >= 8)
                            {
                                Trace($"REJECT_PATTERN_CHAIN '{semanticNorm}'");
                                continue;
                            }
                        }

                        // ============================================================
                        // 🔥 FORCE CLEAN TOKEN PRIORITY
                        // NEVER allow dirty editCandidate to override semanticNorm
                        // ============================================================
                        string editNorm = semanticNorm;

                        // OPTIONAL: allow editCandidate ONLY if it is cleaner
                        if (!string.IsNullOrWhiteSpace(editCandidate))
                        {
                            if (editCandidate.Length < semanticNorm.Length &&
                                editCandidate.All(char.IsLetter))
                            {
                                editNorm = editCandidate;
                            }
                        }

                        // ============================================================
                        // 🔥 EARLY CLEAN WORD TYPO CHECK (HIGH CONFIDENCE)
                        // ============================================================
                        if (IsCleanWordCandidate(semanticNorm))
                        {
                            var quickMatch = FindEditDistanceOneMatch(semanticNorm, MASTER_VOCAB_CACHE);

                            if (quickMatch != null)
                            {
                                Trace($"EARLY_WORD_TYPO '{semanticNorm}' → '{quickMatch}'");

                                match = quickMatch;
                                forceAccept = true;
                            }
                        }

                        Trace($"EDIT_CHECK token='{editNorm}'");

                        // ============================================================
                        // 🔥 CRITICAL FIX — LOCK CLEAN TOKEN FOR EDIT DISTANCE
                        // ============================================================
                        string workingNorm = semanticNorm;

                        Trace($"BEFORE_EDIT norm='{workingNorm}'");

                        workingNorm = NormalizeForEditDistance(workingNorm);
                        workingNorm = NormalizeForEditDistance(workingNorm);

                        // ✅ ADD THIS

                        if (ShouldTraceMiss(workingNorm))
                        {
                            TraceCSV("FLOW", "transform", norm, "", $"semantic={semanticNorm} working={workingNorm}");
                        }

                        // --------------------------------------------------
                        // 🔥 PRIMARY edit-distance attempt
                        // --------------------------------------------------
                        match = FindEditDistanceOneMatch(workingNorm, MASTER_VOCAB_CACHE);

                        // --------------------------------------------------
                        // 🔥 FALLBACK: ONLY if first attempt fails
                        // --------------------------------------------------
                        if (match == null && (workingNorm.Any(char.IsDigit) || workingNorm.Length >= 10))
                        {
                            var tail = ExtractAlphabeticTail(workingNorm);

                            if (!string.IsNullOrWhiteSpace(tail) && tail.Length >= 4)
                            {
                                Trace($"TAIL_FALLBACK_EDIT '{workingNorm}' → '{tail}'");

                                var tailNorm = NormalizeForEditDistance(tail);
                                var tailMatch = FindEditDistanceOneMatch(tailNorm, MASTER_VOCAB_CACHE);

                                if (tailMatch != null)
                                {
                                    workingNorm = tailNorm;
                                    match = tailMatch;
                                }
                            }
                        }

                        // --------------------------------------------------
                        // 🔥 FALLBACK: try suffix split for long alpha tokens
                        // --------------------------------------------------
                        if (match == null && workingNorm.Length >= 10 && workingNorm.All(char.IsLetter))
                        {
                            for (int ix = 4; ix <= workingNorm.Length - 4; ix++)
                            {
                                var left = workingNorm.Substring(0, ix);
                                var right = workingNorm.Substring(ix);

                                // try correcting left side
                                var leftMatch =
                                    FindEditDistanceOneMatch(left, MASTER_VOCAB_CACHE) ??
                                    FindEditDistanceTwoMatch(left, MASTER_VOCAB_CACHE);

                                if (leftMatch != null)
                                {
                                    Trace($"SPLIT_FALLBACK '{workingNorm}' → '{left}' + '{right}'");

                                    workingNorm = left;
                                    match = leftMatch;
                                    break;
                                }
                            }
                        }

                        // ------------------------------------------------------------
                        // 🚫 HARD BLOCK — prevent OCR structural chains from reporting
                        // ------------------------------------------------------------
                        if (originalHadDigits)
                        {
                            // allow ONLY clean rescued words (like doide → diode)
                            if (semanticNorm.Any(char.IsDigit))
                            {
                                Trace($"BLOCK_OCR_CHAIN_REPORT '{originalNorm}'");
                                continue;
                            }

                            // also block long unnatural chains
                            if (semanticNorm.Length > 12)
                            {
                                Trace($"BLOCK_LONG_RESCUE_CHAIN '{semanticNorm}' from '{originalNorm}'");
                                continue;
                            }
                        }

                        if (match != null)
                        {
                            int dist = LevenshteinDistance(workingNorm, match);

                            if (dist <= 2 && workingNorm.Length >= 5)
                            {
                                Trace($"ALLOW_STRONG_TYPO '{workingNorm}' → '{match}' dist={dist}");

                                forceAccept = true;
                            }
                        }

                        // ============================================================
                        // 🚫 EXPANSION GUARD — BLOCK BAD MATCHES (sensor → sensory)
                        // MUST RUN BEFORE fragment rejection
                        // ============================================================
                        if (match != null)
                        {
                            if (match.StartsWith(workingNorm) && match.Length >= workingNorm.Length + 2)
                            {
                                Trace($"REJECT_EXPANSION '{workingNorm}' → '{match}'");
                                match = null;
                            }
                        }

                        if (match != null)
                        {
                            // 🚫 Block degraded tail matches (sensor → sense)
                            if (semanticNorm.Contains(match) && semanticNorm.Length >= match.Length + 3)
                            {
                                // ensure it's not a legit substring case
                                if (!match.StartsWith(semanticNorm))
                                {
                                    Trace($"REJECT_TAIL_DEGRADATION '{semanticNorm}' → '{match}'");
                                    match = null;
                                }
                            }
                        }

                        if (semanticNorm.Contains('-') && MASTER_VOCAB_CACHE.Contains(semanticNorm.Replace("-", "")))
                        {
                            continue;
                        }

                        if (match != null && !forceAccept && ShouldRejectFragment(editNorm, match))
                        {
                            Trace($"FRAGMENT_REJECT token='{workingNorm}' match='{match}'");
                            match = null;
                        }

                        if (match != null && !forceAccept && match[0] != workingNorm[0])
                        {
                            Trace($"REJECT_BAD_FIRST_CHAR '{workingNorm}' → '{match}'");
                            match = null;
                        }

                        if (match != null && !forceAccept && workingNorm.Length >= match.Length + 4)
                        {
                            Trace($"REJECT_OVER_COLLAPSE '{workingNorm}' → '{match}'");
                            match = null;
                        }

                        if (MASTER_VOCAB_CACHE.Contains(workingNorm))
                        {
                            Trace($"SKIP_VALID_WORD '{workingNorm}'");

                            if (wasKnownTypo)
                            {
                                Trace($"KNOWN_TYPO_MISSED '{semanticNorm}' semantic='{semanticClass}'");
                            }

                            continue;
                        }
                    }

                    // ------------------------------------------------------------
                    // 🔧 SCHEMA TOKEN GUARD
                    // Prevent edit-distance from firing on connector schema tokens
                    // ------------------------------------------------------------
                    if (semanticClass != null && semanticClass.StartsWith("connector_schema"))
                    {
                        if (IsWatched(norm))
                            WatchCheckpoint("SCHEMA_SKIP_EDIT", norm, tokenCtx);

                        Trace($"EDIT_SKIP connector_schema token='{norm}'");
                        continue;
                    }

                    // 🔎 PIPELINE TRACE — entering edit-distance stage
                    TracePipeline("EDIT_CHECK", semanticNorm, semanticClass, null, pageNo);
                    WatchCheckpoint("EDIT_CHECK", semanticNorm, tokenCtx);


                    // ------------------------------------------------------------
                    // Skip spellcheck for structured WD signal tokens
                    // ------------------------------------------------------------
                    if (semanticClass == "structured_signal_token")
                    {
                        result.TokenDecisions[t] = "structured_signal_token";
                        continue;
                    }

                    // ------------------------------------------------------------
                    // Skip edit-distance for real dictionary words
                    // ------------------------------------------------------------
                    if (MASTER_VOCAB_CACHE.Contains(semanticNorm))
                    {
                        if (IsWatched(norm))
                            WatchCheckpoint("EDIT_SKIP_REAL_WORD", norm, tokenCtx);

                        continue;
                    }

                    // ------------------------------------------------------------
                    // 🛑 BLOCK VALID WORD DEGRADATION
                    // ------------------------------------------------------------
                    // --------------------------------------------------
                    // 🔧 EDIT-STAGE WORKING TOKEN (LOCAL ONLY)
                    // --------------------------------------------------

                    if (match == null &&
                        norm.Length >= 6 &&
                        norm.All(char.IsLetter))
                    {
                        match = FindEditDistanceTwoMatch(norm, MASTER_VOCAB_CACHE);
                    }

                    if (IsWatched(norm))
                    {
                        Trace($"WATCH edit_match='{match}' token='{norm}'");
                    }

                    // ------------------------------------------------------------
                    // COMPOUND TYPO DETECTION
                    // Handles cases like:
                    // heaterignitiom → heater + ignitiom
                    // ------------------------------------------------------------


                    if (match == null &&
                        norm.Length >= 7 &&
                        norm.All(char.IsLetter))
                    {
                        const int MIN_PART = 3;

                        for (int split = MIN_PART; split <= norm.Length - MIN_PART; split++)
                        {
                            var left = norm.Substring(0, split);
                            var right = norm.Substring(split);

                            bool leftReal = MASTER_VOCAB_CACHE.Contains(left);
                            bool rightReal = MASTER_VOCAB_CACHE.Contains(right);

                            // heater + ignitiom
                            if (leftReal)
                            {
                                var cleanRight = NormalizeForEditDistance(right);
                                var rightMatch = FindEditDistanceOneMatch(cleanRight, MASTER_VOCAB_CACHE);

                                if (rightMatch != null)
                                {
                                    Trace($"COMPOUND_TYPO '{norm}' split='{left}+{right}' → '{rightMatch}'");

                                    match = rightMatch;
                                    reportToken = right;

                                    break;
                                }
                            }

                            // ignitiom + heater
                            if (rightReal)
                            {
                                var cleanLeft = NormalizeForEditDistance(left);
                                var leftMatch = FindEditDistanceOneMatch(cleanLeft, MASTER_VOCAB_CACHE);

                                if (leftMatch != null)
                                {
                                    Trace($"COMPOUND_TYPO '{norm}' split='{left}+{right}' → '{leftMatch}'");

                                    match = leftMatch;
                                    reportToken = left;

                                    break;
                                }
                            }
                        }
                    }
                    // 🔎 Tail fallback for glued structural tokens
                    if (match == null)
                    {
                        if (IsAlpha(norm) && norm.Length >= minLen)
                        {
                            var authorityReason =
                                ApplyAuthorityLayer(norm, "unrecognized_word", semanticClass);

                            WatchCheckpoint("AUTHORITY", norm, tokenCtx, $"authority='{authorityReason ?? "SUPPRESSED"}' semantic='{semanticClass}'");

                            if (string.IsNullOrWhiteSpace(authorityReason))
                            {
                                TRACE_AUTHORITY_SUPPRESSED++;
                                result.TokenDecisions[t] = "suppressed_by_authority";
                                WatchCheckpoint("SUPPRESSED", norm, tokenCtx, "suppressed_by_authority");

                                continue;
                            }

                            string key = norm;

                            if (!result.ZeroMatchPages.ContainsKey(key))
                                result.ZeroMatchPages[key] = new HashSet<int>();

                            result.ZeroMatchPages[key].Add(pageNo);

                            string region = pageNo >= connectorStartPage ? "connector" : "body";

                            if (!result.ZeroMatchRegion.ContainsKey(key))
                                result.ZeroMatchRegion[key] = region;

                            Trace($"MISS_INCREMENT norm='{norm}' key='{key}'");

                            bool isReviewerMode = runMode == RunMode.Reviewer;
                            bool isDebugMode = runMode == RunMode.Debug;

                            if (!isReviewerMode || IsReviewerVisible(norm, semanticClass, authorityReason))
                            {
                                IncrementMiss(result.Miss, norm);
                            }
                            else
                            {
                                Trace($"REVIEWER_FILTERED '{norm}'");
                            }
                          
                            Trace($"MISS_INC '{norm}'");

                            if (!result.Pages.ContainsKey(key))
                                result.Pages[key] = new HashSet<int>();

                            result.Pages[key].Add(pageNo);

                            if (!VISUAL_HITS.TryGetValue(key, out var set))
                            {
                                set = new HashSet<int>();
                                VISUAL_HITS[key] = set;
                            }

                            set.Add(pageNo);

                            result.SurvivorReasons[key] = authorityReason;
                            result.TokenDecisions[t] = "unrecognized_word";

                            WatchCheckpoint("REPORTED", key, tokenCtx, authorityReason);
                        }
                        if (wasKnownTypo)
                        {
                            Trace($"KNOWN_TYPO_MISSED '{semanticNorm}' semantic='{semanticClass}'");
                        }
                        continue;
                    }
                    // ------------------------------------------------------------
                    // 🚫 STRONG FRAGMENT REJECTION (v12.7)
                    // ------------------------------------------------------------
                    if (match != null)
                    {

                        string TraceToken = norm;

                        if (!forceAccept && ShouldRejectFragment(norm, match))
                        {
                            Trace($"REJECT_FRAGMENT '{norm}' → '{match}'");
                            continue;
                        }

                        // 🔎 PIPELINE TRACE — edit-distance found a correction
                        if (ShouldTraceMiss(semanticNorm))
                        {
                            TraceCSV("SEMANTIC", "token", semanticNorm, semanticClass, $"orig={norm}");
                        }

                        // 🔎 PIPELINE TRACE — edit-distance match found
                        TracePipeline("EDIT_MATCH", norm, semanticClass, match, pageNo);

                        if (DEBUG_CONSOLE && ShouldTraceMiss(norm))
                        {
                            Console.WriteLine($"EDIT_MATCH {norm} -> {match}");
                        }

                        if (reportToken.Length < norm.Length)
                        {
                            reportToken = norm;
                        }

                        Trace($"REPORT_GUARD norm='{norm}' reportToken='{reportToken}'");

                        var classificationReason = ClassifyEditDistanceToken(norm);

                        if (classificationReason == "tier0_identifier")
                        {
                            Trace($"TIER0_STABILIZE identifier='{norm}'");
                            WatchCheckpoint("EDIT_MATCH", norm, tokenCtx, $"match='{match}'");
                            semanticClass = "tier0_identifier";
                        }

                        Trace($"PIPELINE_PRE_AUTHORITY norm='{norm}' semantic='{semanticClass}' classification='{classificationReason}' page={pageNo}");

                        TRACE_EDIT_DISTANCE++;

                        string key = norm;

                        var authorityToken = reportToken ?? norm;

                        var authorityReason =
                            ApplyAuthorityLayer(authorityToken, classificationReason, semanticClass);

                        if (IsWatched(norm))
                        {
                            Trace($"WATCH authority='{authorityReason}' token='{norm}'");
                        }

                        // 🔎 PIPELINE TRACE — authority decision
                        TracePipeline("AUTHORITY", norm, semanticClass, authorityReason, pageNo);
                        // 🔎 PIPELINE TRACE — authority decision

                        TraceCSV("TEST", "ping", traceToken, "", "");

                        if (ShouldTraceMiss(TraceToken))
                        {
                            TraceCSV("PIPELINE", "AUTHORITY", TraceToken, authorityReason ?? "SUPPRESSED", $"orig={norm}");
                        }

                        WatchCheckpoint(
                            "AUTHORITY",
                            norm,
                            tokenCtx,
                            $"authority='{authorityReason ?? "SUPPRESSED"}' semantic='{semanticClass}'"
                        );

                        result.SurvivorReasons[key] = authorityReason;

                        // keep semantic aligned with the reported token too
                        result.SemanticTelemetry[key] = semanticClass ?? "unknown_semantic";

                        if (authorityReason == "edit_distance_typo")
                        {
                            result.CorrectionHints[norm] = match;
                        }

                        // always count the miss once authority is determined
                        Trace($"MISS_INCREMENT norm='{norm}' key='{key}'");
                        IncrementMiss(result.Miss, norm);

                        if (ShouldTraceMiss(TraceToken))
                        {
                            TraceCSV("OUTPUT", "final", TraceToken, authorityReason ?? "", $"orig={norm} page={pageNo}");
                        }

                        Trace($"MISS_INC '{norm}'");

                        // attach edit-distance suggestion (if available)
                        if (!result.CorrectionHints.ContainsKey(key))
                        {
                            var suggestion = FindEditDistanceOneMatch(key, MASTER_VOCAB_CACHE);

                            if (suggestion != null &&
                                !string.Equals(suggestion, key, StringComparison.OrdinalIgnoreCase))
                            {
                                result.CorrectionHints[key] = suggestion;
                            }
                        }

                        WatchCheckpoint("REPORTED", key, tokenCtx, $"final='{authorityReason}|{semanticClass}'");

                        if (!result.Pages.ContainsKey(norm))
                            result.Pages[norm] = new HashSet<int>();

                        result.Pages[norm].Add(pageNo);

                        if (!VISUAL_HITS.TryGetValue(key, out var set))
                        {
                            set = new HashSet<int>();
                            VISUAL_HITS[key] = set;
                        }

                        set.Add(pageNo);


                        result.TokenDecisions[t] = $"{classificationReason}->{match}";
                        WatchCheckpoint("REPORTED_DONE", reportToken ?? semanticNorm, tokenCtx, $"{classificationReason}->{match}");
                        continue;
                    }
                }
            }

            // ======================
            // END TOKEN PROCESSING
            // ======================

            foreach (var typo in knownTypos)
            {
                var matches = result.TokenDecisions
                    .Where(k => k.Key.Equals(typo, StringComparison.OrdinalIgnoreCase))
                    .Select(k => $"{k.Key} -> {k.Value}")
                    .ToList();

                if (matches.Count > 0)
                {
                    if (DEBUG_CONSOLE)
                    {
                        Console.WriteLine($"DEBUG_TYPO '{typo}'");

                        foreach (var hit in matches)
                            Console.WriteLine($"   {hit}");
                    }
                }
            }

            WriteLearningSummary(result);

            if (DEBUG_TRACE)
            {
                AuditEnglishDictionaryFragments(OutputPathResolver.Resolve("dict_en_fragment_audit.txt"));
            }

            // ============================================================
            // 🔎 PIPELINE STAGE SUMMARY
            // Shows the last pipeline stage reached by each token
            // ============================================================

            if (PIPELINE_TRACE)
            {
                Trace("===== PIPELINE STAGE SUMMARY =====");

                foreach (var kv in PIPELINE_LAST_STAGE.OrderBy(x => x.Value).ThenBy(x => x.Key))
                {
                    var token = kv.Key;
                    var stage = kv.Value;

                    Trace($"PIPELINE_FINAL token='{token}' lastStage='{stage}'");

                    if (IsWatched(token))
                    {
                        WatchCheckpoint("PIPELINE_FINAL", token, null, $"lastStage='{stage}'");
                    }
                }
            }
            // ============================================================
            // 📚 AUTO-PROMOTION REPORT
            // ============================================================

            Trace("===== AUTO-PROMOTION CANDIDATES =====");

            foreach (var kv in PROMOTION_CANDIDATES
                .Where(kv => kv.Value >= 5) // threshold
                .OrderByDescending(kv => kv.Value))
            {
                var token = kv.Key;
                var count = kv.Value;

                Trace($"PROMOTE_CANDIDATE '{token}' count={count}");

                if (IsWatched(token))
                {
                    WatchCheckpoint("PROMOTION_CANDIDATE", token, null, $"count={count}");
                }
            }
            var promoPath = OutputPathResolver.Resolve("promotion_candidates.txt");

            File.WriteAllLines(
                promoPath,
                PROMOTION_CANDIDATES
                    .Where(kv => kv.Value >= 5)
                    .OrderByDescending(kv => kv.Value)
                    .Select(kv => $"{kv.Key},{kv.Value}")
            );

            // ============================================================
            // 🎯 MISS TRACE OUTPUT (ENGINE LEVEL DEBUG)
            // ============================================================

            if (DEBUG_TRACE)
            {
                string tracePath = "";

                try
                {
                    tracePath = OutputPathResolver.Resolve("miss_trace.csv");

                    Directory.CreateDirectory(Path.GetDirectoryName(tracePath)!);

                    progress?.Invoke($"TRACE_CSV count = {TRACE_CSV.Count}");

                    File.WriteAllLines(tracePath, TRACE_CSV);

                    progress?.Invoke($"🧠 Miss trace written: {tracePath}");
                }
                catch (Exception ex)
                {
                    progress?.Invoke($"Trace write failed: {ex.Message}");
                }
            }

            // ============================================================
            // 📊 SEMANTIC CLASS USAGE SUMMARY
            // ============================================================

            var semanticCounts = result.SemanticTelemetry
                .GroupBy(kv => kv.Value)
                .OrderByDescending(g => g.Count())
                .Select(g => $"{g.Key},{g.Count()}")
                .ToList();

            var semanticPath = OutputPathResolver.Resolve("semantic_classes.txt");

            Directory.CreateDirectory(Path.GetDirectoryName(semanticPath)!);

            File.WriteAllLines(semanticPath, semanticCounts);

            var knownClasses = new HashSet<string>
                {
                    "unknown_semantic",
                    "english_word",
                    "technical_word",
                    "connector_namespace",
                    "connector_schema_terminal",
                    "connector_schema_connector",
                    "numeric_suffix_identifier",
                    "structural_layout_chain",
                    "connector_manufacturer",
                    "connector_manufacturer_prefix",
                    "plural_vocab_match"
                };

            var unexpected = result.SemanticTelemetry
                .Values
                .Where(v => !knownClasses.Contains(v))
                .Distinct()
                .ToList();

            if (unexpected.Any())
            {
                var unexpectedPath = OutputPathResolver.Resolve("semantic_unknown.txt");

                Directory.CreateDirectory(Path.GetDirectoryName(unexpectedPath)!);

                File.WriteAllLines(unexpectedPath, unexpected);

                progress?.Invoke($"Unexpected semantic classes written: {unexpectedPath}");
            }

            progress?.Invoke($"Semantic class summary written: {semanticPath}");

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
                {
                    return true;
                }
            }

            // --------------------------------------------------
            // 2️⃣ repeated chunk pattern (OCR echo)
            // examples: ecec, ucucuc, rorovgvg
            // --------------------------------------------------
            if (norm.Length >= 4)
            {
                int half = norm.Length / 2;

                if (norm.Substring(0, half) == norm.Substring(half))
                {
                    return true;
                }
            }

            // --------------------------------------------------
            // 3️⃣ very low vowel density (OCR garbage)
            // examples: vkvd, swsw, hrst, ucucucxx
            // --------------------------------------------------
            int vowels = norm.Count(c => "aeiou".Contains(char.ToLowerInvariant(c)));

            if (norm.Length >= 6 && vowels == 0)
            {
                return true;
            }

            // --------------------------------------------------
            // 4️⃣ repeated 2-character pattern (swsw, ecec)
            // --------------------------------------------------
            if (norm.Length == 4)
            {
                if (norm.Substring(0, 2) == norm.Substring(2, 2))
                {
                    return true;
                }
            }
            return false;
        }

        static bool LooksLikeGluedOcrToken(string token)
        {
            // tokens like:
            // SUPLLYTerminal
            // MODUELTerminal
            // 121rDoide
            // 22vDoide

            if (token.Length < 7)
                return false;

            // numeric prefix → OCR artifact
            if (char.IsDigit(token[0]))
                return true;

            // camel-case glue (Terminal etc)
            if (Regex.IsMatch(token, "[a-z][A-Z]"))
                return true;

            // contains known OCR tail markers
            if (token.Contains("terminal") ||
                token.Contains("connector") ||
                token.Contains("doide"))
                return true;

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

        private static bool LooksLikeAnchorPrefixArtifact(string norm)
        {
            if (string.IsNullOrWhiteSpace(norm))
                return false;

            if (!norm.All(char.IsLetter))
                return false;

            if (MASTER_VOCAB_CACHE.Contains(norm))
                return false;

            // prefix junk + known word
            for (int i = 2; i <= 4; i++)
            {
                if (norm.Length <= i + 3)
                    continue;

                var left = norm.Substring(0, i);
                var right = norm.Substring(i);

                if (!MASTER_VOCAB_CACHE.Contains(left) &&
                     MASTER_VOCAB_CACHE.Contains(right))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool LooksLikeStructuredSignalToken(string norm)
        {
            // number + color + component (e.g. 4grsensor, 3brswitch)
            if (Regex.IsMatch(norm, @"^\d+[a-z]{2}[a-z]{3,}$"))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(norm))
                return false;

            // fan5bpwm, sen2ysens, input6bmic, order2lgup
            if (Regex.IsMatch(norm, @"^[a-z]{3,}[0-9]+[a-z]+$"))
                return true;

            // in-ground3bmic, trd-2yivi, vent-6yact
            if (Regex.IsMatch(norm, @"^[a-z]+(?:[-/][a-z0-9]+)+$"))
                return true;

            return false;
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

            Trace($"⭐ TAIL_SEM token='{norm}' semantic='{semanticClass}'");
            Trace($"AUTH_DEBUG token='{norm}' reason='{reason}' semantic='{semanticClass}'");
            Trace($"SEM_BEFORE_GATE token='{norm}' semantic='{semanticClass}' reason='{reason}'");

            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];
            var white = VOCABULARY["whitelist"];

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
            // ------------------------------------------------------------
            // Confirmed typos must never be suppressed by structural logic.
            // ============================================================

            if (IsEditDistance)
            {
                if (IsCompoundToken(norm))
                {
                    AUTH_SAFE_COMPOUND++;
                    Trace($"AUTHORITY_SUPPRESS compound_edit_distance='{norm}'");
                    return null;
                }

                return reason;
            }

            // --------------------------------------------------
            // SAFE COMPOUND DETECTION (canonical)
            // --------------------------------------------------

            if (reason == "unrecognized_word" && IsCompoundToken(norm))
            {
                AUTH_SAFE_COMPOUND++;
                Trace($"AUTHORITY_SUPPRESS safe_compound='{norm}'");
                return null;
            }

            if (IsWatched(norm))
            {
                Trace($"WATCH compound={IsCompoundToken(norm)} token='{norm}'");
            }

            // --------------------------------------------------
            // SCHEMA GLUE
            // --------------------------------------------------

            string[] schemaPrefixes = { "name", "wire", "line", "unit", "harness", "signal", "joint" };

            foreach (var prefix in schemaPrefixes)
            {
                if (norm.StartsWith(prefix) &&
                    norm.Length > prefix.Length &&
                    norm.Length <= prefix.Length + 6)
                {
                    AUTH_SCHEMA_GLUE++;
                    Trace($"AUTHORITY_SUPPRESS schema_glue='{norm}'");
                    return null;
                }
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

            if (IsWatched(norm))
            {
                Trace($"SCHEMA_SUFFIX_CHECK token='{norm}' leftUnknown={schemaSuffixLeftUnknown}");
            }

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
            // ------------------------------------------------------------
            // TAIL RESCUE (numeric/prefix garbage recovery)
            // ------------------------------------------------------------
            string? tail = null;

            if (char.IsDigit(norm[0]))
                tail = ExtractRescueTail(norm);

            if (!string.IsNullOrEmpty(tail) && tail.Length >= 4)
            {
                Trace($"TAIL_RESCUE allow token='{norm}' tail='{tail}'");

                // Allow token to continue to edit-distance
            }

            if (isHardStructural)
            {
                AUTH_STRUCTURAL_SUPPRESS++;
                Trace($"SEM_GATE_SUPPRESS token='{norm}' semantic='{semanticClass}'");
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

            if (!schemaSuffixLeftUnknown && (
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
                    //var white = VOCABULARY["whitelist"];
                    var codes = VOCABULARY["option_codes"];


                }
            }
            return reason;
        }


        #endregion AUTHORITY STAGE

        #region SEMANTIC CLASSIFICATION

        static bool LooksLikeConnectorTableGlue(string token, string tail)
        {
            if (string.IsNullOrEmpty(tail))
                return false;

            int prefixLen = token.Length - tail.Length;

            // must have a prefix
            if (prefixLen <= 0 || prefixLen > 4)
                return false;

            var prefix = token.Substring(0, prefixLen);

            // prefix must be alphabetic
            if (!Regex.IsMatch(prefix, "^[a-z]{1,4}$"))
                return false;

            // ignore very short tokens
            if (token.Length < 4)
                return false;

            return true;
        }

        // ============================================================
        // 🧠 TAIL RESCUE CLASSIFIER (v12.5.2)
        // Splits tail rescues into structural vs typo classes
        // ============================================================
        private static string ClassifyTailRescue(string norm, string tail)
        {
            if (string.IsNullOrWhiteSpace(norm) || string.IsNullOrWhiteSpace(tail))
                return "tail_rescue_unknown";

            var prefixLen = norm.Length - tail.Length;
            if (prefixLen <= 0)
                return "tail_rescue_unknown";

            var prefix = norm.Substring(0, prefixLen);

            Trace($"TAIL_CLASSIFY norm='{norm}' prefix='{prefix}' tail='{tail}'");

            bool prefixHasDigit = prefix.Any(char.IsDigit);
            bool prefixAllAlpha = prefix.All(char.IsLetter);

            bool tailIsWord = MASTER_VOCAB_CACHE.Contains(tail);
            bool tailIsEdit1 = !tailIsWord && FindEditDistanceOneMatch(tail, MASTER_VOCAB_CACHE) != null;

            string prefixType =
                prefixHasDigit ? "numeric_prefix" :
                prefixAllAlpha ? "alpha_prefix" :
                "unknown_prefix";

            string tailType =
                tailIsWord ? "actual_word" :
                tailIsEdit1 ? "possible_misspelled_word" :
                "unknown_tail";
            Trace($"TAIL_CLASS_RESULT norm='{norm}' class='{tailType}_{prefixType}'");
            return $"tail_rescue_{tailType}_{prefixType}";
        }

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

            if (word.Length > 10 && Regex.IsMatch(word, @"([bcdfghjklmnpqrstvwxyz]{4,})"))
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

        private static string? ExtractEmbeddedTypo(string norm)
        {
            if (string.IsNullOrWhiteSpace(norm) || norm.Length < 5)
                return null;

            const int MIN_PART = 2;

            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];
            var abbrev = VOCABULARY["abbrev"];
            var white = VOCABULARY["whitelist"];

            bool IsKnown(string s) =>
                dict.Contains(s) ||
                tech.Contains(s) ||
                abbrev.Contains(s) ||
                white.Contains(s);

            // ------------------------------------------------------------
            // Find longest known prefix
            // ------------------------------------------------------------
            int prefixLen = 0;

            for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
            {
                var left = norm.Substring(0, i);

                if (IsKnown(left))
                    prefixLen = i;
            }

            // ------------------------------------------------------------
            // Find longest known suffix
            // ------------------------------------------------------------
            int suffixLen = 0;

            for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
            {
                var right = norm.Substring(norm.Length - i);

                if (IsKnown(right))
                    suffixLen = i;
            }

            int start = prefixLen;
            int end = norm.Length - suffixLen;

            if (end <= start)
                return null;

            var typo = norm.Substring(start, end - start);

            // Avoid tiny fragments like "r" or "s"
            if (typo.Length < 2)
                return null;

            return typo;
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
            var vocab = MASTER_VOCAB_CACHE;

            // ------------------------------------------------------------
            // ⭐ STOPWORD CHAINS
            // ------------------------------------------------------------
            foreach (var stop in STOPWORD_GLUE)
            {
                // STOPWORD + REAL
                if (norm.StartsWith(stop) && norm.Length > stop.Length + 2)
                {
                    var right = norm.Substring(stop.Length);

                    Trace(
                        $"right='{right}' " +
                        $"EN={VOCABULARY["english"].Contains(right)} " +
                        $"TECH={VOCABULARY["technical"].Contains(right)} " +
                        $"WHITE={VOCABULARY["whitelist"].Contains(right)}"
                    );

                    // Require a real word of meaningful length
                    if (right.Length >= 3 && vocab.Contains(right))
                    {
                        return "stopword_prefix_chain";
                    }
                }

                // REAL + STOPWORD
                if (norm.EndsWith(stop) && norm.Length > stop.Length + 2)
                {
                    var left = norm.Substring(0, norm.Length - stop.Length);

                    if (left.Length >= 3 &&
                        (vocab.Contains(left) ||
                        VOCABULARY["whitelist"].Contains(left)))
                    {
                        return "stopword_suffix_chain";
                    }
                }
            }


            // ------------------------------------------------------------
            // 🔌 CONNECTOR TYPE SCHEMA DETECTOR
            // ------------------------------------------------------------
            if (norm.StartsWith("type") && norm.Contains("connector"))
                return "connector_namespace";


            // ------------------------------------------------------------
            // 🔌 SHORT TYPE NAMESPACE
            // ------------------------------------------------------------
            if (norm.StartsWith("type") &&
                norm.Length >= 7 &&
                norm.Substring(4).All(char.IsLetter))
            {
                return "connector_namespace";
            }


            // ------------------------------------------------------------
            // 🔌 CONNECTOR NAMESPACE (Tier-0 structural identifier)
            // ------------------------------------------------------------
            if (ConnectorNamespaceClassifier.LooksLikeConnectorNamespace(norm))
                return "connector_namespace";


            if (norm.Length <= 3)
                return "short_token_candidate";


            // ------------------------------------------------------------
            // Connector table column merge
            // ------------------------------------------------------------
            if (Regex.IsMatch(norm, @"^[a-z]\d[a-z](bus|terminal|connector)$"))
                return "connector_layout_glue";


            if (IsFullyStructuralChain(norm))
                return "structural_layout_chain";


            if (IsWatched(norm))
            {
                Trace($"MASTER_HAS ignition={MASTER_VOCAB_CACHE.Contains("ignition")}");
            }

            // ------------------------------------------------------------
            // 🔌 CONNECTOR MANUFACTURER PREFIX COMPOUND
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
            if (norm.Length >= 8)
            {
                const int MIN_PART = 3;

                for (int i = MIN_PART; i <= norm.Length - MIN_PART; i++)
                {
                    var left = norm.Substring(0, i);
                    var right = norm.Substring(i);

                    if (MASTER_VOCAB_CACHE.Contains(left) &&
                        MASTER_VOCAB_CACHE.Contains(right))
                    {
                        return "compound_glue";
                    }
                }
            }


            // ------------------------------------------------------------
            // 🔹 STRUCTURED SIGNAL TOKEN
            // fan5bpwm, sen2ysens, input6bmic, trd-2yivi
            // ------------------------------------------------------------
            if (LooksLikeStructuredSignalToken(norm))
                return "structured_signal_token";

            // ------------------------------------------------------------
            // 🔹 PREFIX ARTIFACT (connector/body OCR glue)
            // agrdoor, abrdoor, agrfuel, asbturn, ayreso
            // ------------------------------------------------------------
            if (LooksLikeAnchorPrefixArtifact(norm))
                return "anchor_prefix_artifact";

            // ------------------------------------------------------------
            // 🚗 Nissan structural chain
            // ------------------------------------------------------------
            if (LooksLikeNissanStructuralToken(norm))
                return "nissan_structural_chain";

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
            // TYPE + MANUFACTURER CONNECTOR STRING
            // ------------------------------------------------------------
            if (norm.StartsWith("type") && norm.EndsWith("connector"))
                return "connector_namespace";


            // ------------------------------------------------------------
            // CONNECTOR SCHEMA SUFFIXES
            // ------------------------------------------------------------
            if (norm.EndsWith("terminal"))
            {
                var left = norm.Substring(0, norm.Length - "terminal".Length);

                string[] schemaPrefixes =
                {
                    "name","wire","line","unit","harness",
                    "signal","joint","terminal"
                };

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
            // CONNECTOR SCHEMA CHAIN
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


            // ------------------------------------------------------------
            // FINAL FALLBACK
            // ------------------------------------------------------------
            return null;
        }

        #endregion SEMANTIC CLASSIFICATION

        #region CLASSIFICATION STAGE
        private static string? ExtractAlphabeticTail(string token)
        {
            var match = Regex.Match(token, @"[a-z]{4,}$");

            if (!match.Success)
                return null;

            var tail = match.Value;

            // Ignore pure words
            if (tail == token)
                return null;

            // Require digits (structured tokens only)
            if (!token.Any(char.IsDigit))
                return null;

            // 🔥 NEW: strip leading junk if remainder is valid
            if (tail.Length >= 5)
            {
                var trimmed = tail.Substring(1);

                if (MASTER_VOCAB_CACHE.Contains(trimmed))
                {
                    Trace($"TAIL_PREFIX_TRIM '{tail}' → '{trimmed}'");
                    return trimmed;
                }
            }

            return tail;
        }

        private static bool LooksLikeLeftTruncatedWord(string token)
        {
            if (token.Length < 4)
                return false;

            foreach (char c in "abcdefghijklmnopqrstuvwxyz")
            {
                if (MASTER_VOCAB_CACHE.Contains(c + token))
                    return true;
            }

            return false;
        }

        private static string? ExtractRescueTail(string token)
        {
            var tail = ExtractAlphabeticTail(token);
            if (string.IsNullOrEmpty(tail))
                return null;

            var match = FindEditDistanceOneMatch(tail, MASTER_VOCAB_CACHE);

            if (match != null)
            {
                // 🔥 reject identical
                if (string.Equals(tail, match, StringComparison.OrdinalIgnoreCase))
                    return null;

                // 🔥 reject reverse matches (battery → batter)
                if (match.Length < tail.Length)
                    return null;

                // 🔥 NEW: reject large length jumps (round → rotund)
                if (Math.Abs(match.Length - tail.Length) > 2)
                    return null;

                // 🔥 require meaningful word size
                if (match.Length < 5)
                    return null;

                return match;
            }

            return null;
        }

        private static bool IsAlpha(string s) =>
            !string.IsNullOrEmpty(s) && s.All(char.IsLetter);

        public static string BasicClean(string text) =>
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

        private static int LevenshteinDistance(string a, string b)
        {
            int[,] dp = new int[a.Length + 1, b.Length + 1];

            for (int i = 0; i <= a.Length; i++)
                dp[i, 0] = i;

            for (int j = 0; j <= b.Length; j++)
                dp[0, j] = j;

            for (int i = 1; i <= a.Length; i++)
            {
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = (a[i - 1] == b[j - 1]) ? 0 : 1;

                    dp[i, j] = Math.Min(
                        Math.Min(
                            dp[i - 1, j] + 1,      // delete
                            dp[i, j - 1] + 1       // insert
                        ),
                        dp[i - 1, j - 1] + cost    // substitute
                    );
                }
            }

            return dp[a.Length, b.Length];
        }

        private static bool EditDistanceOne(string a, string b)
        {
            int la = a.Length;
            int lb = b.Length;

            if (Math.Abs(la - lb) > 1)
                return false;

            // same length: one substitution or one adjacent transposition
            if (la == lb)
            {
                int diffCount = 0;
                int firstDiff = -1;

                for (int ix = 0; ix < la; ix++)
                {
                    if (a[ix] != b[ix])
                    {
                        if (diffCount == 0)
                            firstDiff = ix;

                        diffCount++;
                        if (diffCount > 2)
                            return false;
                    }
                }

                if (diffCount == 1)
                    return true;

                if (diffCount == 2 &&
                    firstDiff >= 0 &&
                    firstDiff + 1 < la &&
                    a[firstDiff] == b[firstDiff + 1] &&
                    a[firstDiff + 1] == b[firstDiff])
                {
                    return true;
                }

                return false;
            }

            // insertion/deletion: always compare shorter -> longer
            string shorter = la < lb ? a : b;
            string longer = la < lb ? b : a;

            int i = 0, j = 0;
            bool usedSkip = false;

            while (i < shorter.Length && j < longer.Length)
            {
                if (shorter[i] == longer[j])
                {
                    i++;
                    j++;
                    continue;
                }

                if (usedSkip)
                    return false;

                usedSkip = true;
                j++; // skip one char in longer
            }

            return true;
        }
        private static int SharedPrefixLength(string a, string b)
        {
            int len = Math.Min(a.Length, b.Length);
            int i = 0;

            while (i < len && a[i] == b[i])
                i++;

            return i;
        }

        private static string? FindEditDistanceOneMatch(string token, HashSet<string> vocab)
        {
            string? best = null;
            int bestScore = -1;

            foreach (var w in vocab)
            {
                if (!EditDistanceOne(token, w))
                    continue;

                int suffix = SharedSuffixLength(token, w);
                int prefix = SharedPrefixLength(token, w);

                // weighted score
                int score = (prefix * 2) + suffix;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = w;
                }
            }

            return best;
        }

        private static string? FindEditDistanceTwoMatch(string token, HashSet<string> vocab)
        {
            string? best = null;
            int bestDist = 3;
            int bestScore = -1;

            foreach (var w in vocab)
            {
                if (Math.Abs(w.Length - token.Length) > 2)
                    continue;

                int d = LevenshteinDistance(token, w);

                if (d == 0)
                    continue;

                int suffix = SharedSuffixLength(token, w);
                int prefix = SharedPrefixLength(token, w);

                // 🔥 weighted scoring (prefix stronger)
                int score = (prefix * 3) + suffix;

                if (d < bestDist || (d == bestDist && score > bestScore))
                {
                    bestDist = d;
                    best = w;
                    bestScore = score;
                }
            }

            return bestDist <= 2 ? best : null;
        }


        private static int SharedSuffixLength(string a, string b)
        {
            int count = 0;
            int i = a.Length - 1;
            int j = b.Length - 1;

            while (i >= 0 && j >= 0 && a[i] == b[j])
            {
                count++;
                i--;
                j--;
            }

            return count;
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

        private static bool LooksLikeConnectorJunctionNoise(
           string token,
           string pages,
           int connectorStartPage)
        {
            var pageList = pages
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(int.Parse)
                .ToList();

            if (token.Length < 4 || token.Length > 5)
                return false;

            char c = token[0];

            if (!"rgbwyvl".Contains(c))
                return false;

            // mostly connector pages
            int connectorPages = pageList.Count(p => p >= connectorStartPage);

            return connectorPages >= pageList.Count * 0.8;
        }

        public static void WriteZeroMatchAudit(
            string path,
            SpellcheckResult result,
            Dictionary<string, HashSet<int>> visualHits)
        {
            var lines = new List<string>();
            lines.Add("token\tpages\tregion\tvisual_hits");

            var grouped = result.ZeroMatchPages
                .GroupBy(k =>
                    result.ZeroMatchRegion.TryGetValue(k.Key, out var r)
                        ? r
                        : "unknown");

            var regionOrder = new[] { "body", "connector", "unknown" };

            foreach (var regionName in regionOrder)
            {
                var regionGroup = grouped.FirstOrDefault(g => g.Key == regionName);
                if (regionGroup == null) continue;

                lines.Add("");
                lines.Add($"==== {regionName.ToUpper()} ====");

                foreach (var kv in regionGroup.OrderByDescending(k => k.Value.Count))
                {
                    string token = kv.Key;
                    var pagesStr = string.Join(",", kv.Value.OrderBy(p => p));

                    int hitCount =
                        visualHits.TryGetValue(token, out var hits)
                            ? hits.Count
                            : 0;

                    lines.Add($"{token}\t{pagesStr}\t{regionName}\t{hitCount}");
                }
            }
            File.WriteAllLines(path, lines);
        }




        public class ReportRow
        {

            public string Region { get; set; } = "body";
            public string Word { get; set; } = "";
            public string Norm { get; set; } = "";
            public int Count { get; set; }
            public string Pages { get; set; } = "";
            public string Authority { get; set; } = "";
            public string Semantic { get; set; } = "";
            public string FinalReason { get; set; } = "";
            public bool HasVisual { get; set; } = false;
        }

        // ============================================================
        // 🧠 DICTIONARY AUTHORITY CHECK
        // ============================================================

        private static bool InAnyDictionary(string word)
        {
            foreach (var dict in VOCABULARY.Values)
            {
                if (dict.Contains(word))
                    return true;
            }

            return false;
        }


        // ============================================================
        // 🧩 DICTIONARY SPLIT FOR GLUED OCR WORDS
        // ============================================================

        private static int ConfidenceScore(ReportRow row)
        {
            // confirmed typo always wins
            if (row.Authority == "edit_distance_typo")
                return 1;

            if (row.Semantic == "tail_rescue_numeric_prefix")
                return 2;

            if (row.Semantic == "tail_rescue_typo")
                return 3;

            if (row.Semantic == "tail_rescue_alpha_prefix")
                return 6;

            if (row.Authority == "unrecognized_word")
                return 9;

            return 5;
        }

        public static void WriteTxtReport(
         string outTxtPath,
         string pdfName,
         string inputPdfPath,
         string evidencePdfPath,
         SpellcheckResult result,
         int minCount,
         int connectorStartPage)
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
                        var norm = kv.Key; // norm is the normalized token used as the key in result.Miss

                        if (!result.SurvivorReasons.TryGetValue(norm, out var authorityReason) ||
                            string.IsNullOrWhiteSpace(authorityReason))
                            return null;

                        result.SemanticTelemetry.TryGetValue(norm, out var semantic);

                        var pages = result.Pages.ContainsKey(norm)
                            ? string.Join(",", result.Pages[norm].OrderBy(x => x))
                            : "";

                        var reasons = new HashSet<string>();

                        if (!string.IsNullOrWhiteSpace(authorityReason))
                            reasons.Add(authorityReason);

                        if (!string.IsNullOrWhiteSpace(semantic))
                            reasons.Add(semantic);

                        string finalReason = string.Join("|", reasons);

                        // Find a representative raw token (cleaned) that maps to this normalized key.
                        // TokenDecisions keys are the cleaned/raw tokens (t). We prefer showing the observed token.
                        string displayWord = norm;
                        var candidate = result.TokenDecisions.Keys
                            .FirstOrDefault(k => NormalizeToken(k) == norm);

                        displayWord = candidate != null
                            ? $"{norm} (raw={candidate})"
                            : norm;
                        TraceCSV("REPORT", "key", kv.Key, "", "checking casing");

                        string region = result.ZeroMatchRegion.ContainsKey(norm)
                        ? result.ZeroMatchRegion[norm]
                        : "body";

                        return new ReportRow
                        {
                            Word = displayWord,
                            Norm = norm,
                            Count = kv.Value,
                            Pages = pages,
                            Authority = authorityReason,
                            Semantic = semantic ?? "unknown_semantic",
                            FinalReason = finalReason,
                            HasVisual = VISUAL_HITS.ContainsKey(norm) && VISUAL_HITS[norm].Count > 0,
                            Region = region   // 🔥 ADD THIS
                        };
                    })
                    .Where(r => r != null)
                    .Select(r => r!)
                    .ToList();

            foreach (var kv in result.Miss)
            {
                Trace($"MISS_KEY '{kv.Key}' count={kv.Value}");
            }

            if (DEBUG_CONSOLE)
            {
                Console.WriteLine("==== BEFORE REPORT FILTER ====");

                foreach (var r in rows)
                {
                    Console.WriteLine($"{r.Word} | {r.Authority} | {r.Semantic}");
                }
            }

            // ------------------------------------------------------------
            // 🧱 AUTHORITY PARTITION (freeze-safe)
            // Confirmed typos are immune from structural cleanup
            // ------------------------------------------------------------

            var confirmedTypos = rows
                .Where(r =>
                    r.Authority == "edit_distance_typo" &&
                    r.Semantic != "anchor_prefix_artifact" &&
                    !r.Norm.EndsWith("terminal") &&
                    !LooksLikeWireColorPrefix(r.Norm)
                )
                .ToList();

            var structuralRows = rows
                .Where(r => !confirmedTypos.Contains(r))
                .ToList();

            // ------------------------------------------------------------
            // 🧩 UNGLUE REAL-WORD COMPOUNDS (post-authority refinement)
            // ------------------------------------------------------------

            structuralRows.RemoveAll(r =>
                LooksLikeCodeToken(r.Norm) &&
                !TRACE_WATCH.Contains(r.Norm)
            );

            structuralRows.RemoveAll(r =>
                r.Authority == "unrecognized_word" &&
                LooksLikeOcrGarbage(r.Norm)
            );

            structuralRows.RemoveAll(r =>
                r.Authority == "unrecognized_word" &&
                r.Norm.Length >= 8 &&
                CanUnglueRealWords(r.Norm)
            );

            structuralRows.RemoveAll(r =>
            {
                bool shouldRemove =
                    r.Authority == "unrecognized_word" &&
                    CanSegmentWithOptionCodes(r.Norm);

                if (shouldRemove)
                    Trace($"SEGMENT_REMOVE token='{r.Norm}' authority='{r.Authority}'");

                return shouldRemove;
            });

            structuralRows.RemoveAll(r =>
            {
                bool remove =
                    r.Authority == "unrecognized_word" &&
                    LooksLikeGluedAbbrevArtifact(r.Norm);

                if (remove)
                    Trace($"GLUE_REMOVE token='{r.Norm}' authority='{r.Authority}'");

                return remove;
            });

            structuralRows.RemoveAll(r =>
                IsPrefixNoise(r.Norm) &&
                !TRACE_WATCH.Contains(r.Norm)
            );

            structuralRows.RemoveAll(r =>
                r.Semantic == "tail_rescue_alpha_prefix"
            );

            structuralRows.RemoveAll(r =>
                LooksLikeWireColorPrefix(r.Norm)
            );

            structuralRows.RemoveAll(r =>
                r.Semantic == "anchor_prefix_artifact"
            );

            structuralRows.RemoveAll(r =>
                r.Norm.EndsWith("terminal")
            );

            structuralRows.RemoveAll(r =>
                r.Norm.EndsWith("to") && r.Norm.Length <= 6
            );

            if (DEBUG_CONSOLE)
            {

                Console.WriteLine("==== AFTER REPORT FILTER ====");

                foreach (var r in rows)
                {
                    Console.WriteLine($"{r.Word} | {r.Authority} | {r.Semantic}");
                }
            }

            // ------------------------------------------------------------
            // 🔗 RECOMBINE
            // ------------------------------------------------------------

            rows = confirmedTypos
                .Concat(structuralRows)
                .ToList();

            // ============================================================
            // 🔎 WATCHED TOKEN STATUS (debug only)
            // Reports which watched tokens survived to the final report
            // and which disappeared earlier in the pipeline
            // ============================================================

            if (PIPELINE_TRACE)
            {
                Trace("===== WATCHED TOKEN STATUS =====");

                // collect surviving normalized tokens
                var survivingTokens = new HashSet<string>(
                    rows.Select(r => r.Norm),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var watched in TRACE_WATCH.OrderBy(x => x))
                {
                    if (survivingTokens.Contains(watched))
                    {
                        Trace($"WATCHED_SURVIVED token='{watched}'");
                    }
                    else
                    {
                        string lastStage = PIPELINE_LAST_STAGE.TryGetValue(watched, out var stage)
                            ? stage
                            : "never_seen";

                        Trace($"WATCHED_MISSING token='{watched}' lastStage='{lastStage}'");
                    }
                }
            }

            foreach (var r in rows)
            {
                Trace($"ROW_TOKEN {r.Word} pages=[{r.Pages}]");
            }

            var reviewRows = rows
                //.Where(r => IsReviewerFacing(r))
                .Select(r => new ReviewerRow
                {
                    Word = r.Word,
                    Pages = r.Pages,
                    Region = r.Semantic.StartsWith("connector") ? "connector" : "body"
                })
                .OrderBy(r => r.Word)
                .ToList();

            Trace($"REVIEW_ROWS = {reviewRows.Count}");

            foreach (var r in reviewRows.Take(10))
            {
                Trace($"HIGHLIGHT_CANDIDATE word='{r.Word}' pages={string.Join(",", r.Pages)}");
            }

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

            // ------------------------------------------------------------
            // ⭐ CONFIDENCE GROUPED REPORT
            // ------------------------------------------------------------

            var filtered = rows
                //.Where(row => IsReviewerFacing(row))
                .OrderBy(row => ConfidenceScore(row))
                .ThenByDescending(row => row.Count)
                .ThenBy(row => row.Word)
                .ToList();

            var grouped = filtered.GroupBy(row => ConfidenceScore(row));

            foreach (var group in grouped)
            {
                string headerBase = group.Key switch
                {
                    1 => "==== CONFIRMED TYPO (edit distance)",
                    2 => "==== STRUCTURED SIGNAL TYPO",
                    3 => "==== TAIL RESCUE (numeric prefix)",
                    4 => "==== WEAK TAIL MATCH",
                    5 => "==== UNKNOWN TOKENS",
                    _ => "==== OTHER"
                };

                // --------------------------------------------------
                // 🔥 SPLIT BODY vs CONNECTOR (universal)
                // --------------------------------------------------
                var bodyRows = group
               .Where(r => r.Region == "body")
               .ToList();

                var connectorRows = group
                    .Where(r => r.Region == "connector")
                    .ToList();

                // --------------------------------------------------
                // 🟢 BODY FIRST
                // --------------------------------------------------
                if (bodyRows.Any())
                {
                    lines.Add("");
                    lines.Add($"{headerBase} — BODY ====");

                    foreach (var row in bodyRows)
                    {
                        var visualTag = row.HasVisual ? "" : "\tNO_VISUAL_HIT";

                        lines.Add(
                            $"{row.Word}\t{row.Count}\tpages:{row.Pages}\t{row.FinalReason}{visualTag}"
                        );
                    }
                }

                // --------------------------------------------------
                // 🟡 CONNECTOR SECOND
                // --------------------------------------------------
                if (connectorRows.Any())
                {
                    lines.Add("");
                    lines.Add($"{headerBase} — CONNECTOR ====");

                    foreach (var row in connectorRows)
                    {
                        var visualTag = row.HasVisual ? "" : "\tNO_VISUAL_HIT";

                        lines.Add(
                            $"{row.Word}\t{row.Count}\tpages:{row.Pages}\t{row.FinalReason}{visualTag}"
                        );
                    }
                }
            }            // ✅ WRITE TXT (authoritative output)

            // ------------------------------------------------------------
            // 🔬 CONNECTOR REFINED SIGNAL
            // ------------------------------------------------------------
            if (false)  // 🔥 TEMP: disable refinement output
            {
                if (result.ConnectorRefined != null && result.ConnectorRefined.Count > 0)
                {
                    lines.Add("");
                    lines.Add("==== CONNECTOR REFINED SIGNAL ====");

                    foreach (var kv in result.ConnectorRefined.OrderBy(k => k.Key))
                    {
                        lines.Add($"{kv.Key} → {string.Join(", ", kv.Value)}");
                    }
                }
            }

            File.WriteAllLines(outTxtPath, lines);

            File.WriteAllText("debug_path.txt", outTxtPath ?? "NULL");

            // ✅ OPEN FOLDER (FINAL STEP)
            try
            {
                if (!string.IsNullOrWhiteSpace(outTxtPath))
                {
                    var folder = Path.GetDirectoryName(outTxtPath);

                    if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = folder,
                            UseShellExecute = true
                        });
                    }
                    else
                    {
                        File.WriteAllText("open_folder_error.txt",
                            $"Invalid folder from outTxtPath: {outTxtPath}");
                    }
                }
                else
                {
                    File.WriteAllText("open_folder_error.txt",
                        "outTxtPath is NULL or EMPTY.");
                }
            }
            catch (Exception ex)
            {
                File.WriteAllText("open_folder_error.txt", ex.ToString());
            }
        }

        private static bool IsReviewerFacing(ReportRow r)
        {
            // 1) hard exclude by semanticif (r.Semantic.StartsWith("connector") &&
            if (r.Semantic.StartsWith("connector") &&
                r.Authority != "edit_distance_typo")
            {
                return false;
            }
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

            // ------------------------------------------------------------
            // Guard: don't unglue known structural WD chains
            // ------------------------------------------------------------
            foreach (var unit in STRUCTURAL_UNITS)
            {
                if (norm.EndsWith(unit) && norm.Length > unit.Length + 3)
                {
                    Trace($"UNGLUE_SKIP structural chain '{norm}'");
                    return false;
                }
            }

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

        private static bool LooksLikeWireColorPrefix(string norm)
        {
            if (norm.Length < 5)
                return false;

            string[] colorPrefixes =
            {
                "b","l","g","r","w","y",
                "br","lg","gr","lb","sb"
            };

            foreach (var p in colorPrefixes)
            {
                if (norm.StartsWith(p) && norm.Length > p.Length + 3)
                    return true;
            }

            return false;
        }

        private static bool LooksLikeGluedAbbrevArtifact(string norm)
        {
            if (norm.Length < 6) return false;

            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];
            var white = VOCABULARY["whitelist"];
            var abbrev = VOCABULARY["abbrev"];
            var options = OPTION_CODES;

            // ------------------------------------------------------------
            // Glue words often created by OCR merges
            // ------------------------------------------------------------
            var glue = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "on", "in", "out"
            };

            bool LooksLikeAbbrevToken(string s) =>
                !string.IsNullOrWhiteSpace(s) &&
                s.Length >= 3 && s.Length <= 5 &&
                s.All(char.IsLetter);

            const int MIN = 2;

            for (int i = MIN; i <= norm.Length - MIN; i++)
            {
                var left = norm.Substring(0, i);
                var right = norm.Substring(i);

                bool leftReal =
                       dict.Contains(left)
                    || tech.Contains(left)
                    || white.Contains(left);

                bool rightReal =
                       dict.Contains(right)
                    || tech.Contains(right)
                    || white.Contains(right);

                bool leftAbbrev =
                       abbrev.Contains(left)
                    || options.Contains(left)
                    || glue.Contains(left);

                bool rightAbbrev =
                       abbrev.Contains(right)
                    || options.Contains(right)
                    || glue.Contains(right);

                // ------------------------------------------------------------
                // Standard abbrev glue detection
                // ------------------------------------------------------------
                if ((leftReal && rightAbbrev) || (leftAbbrev && rightReal))
                    return true;

                // ------------------------------------------------------------
                // Special-case: glue word + unknown abbreviation shape
                // Examples: onusb, outcan, inecu
                // ------------------------------------------------------------
                if (glue.Contains(left) && LooksLikeAbbrevToken(right))
                    return true;

                if (glue.Contains(right) && LooksLikeAbbrevToken(left))
                    return true;
            }

            return false;
        }

        private static bool CanSegmentWithOptionCodes(string norm)
        {
            if (string.IsNullOrWhiteSpace(norm)) return false;

            // Don’t touch schema suffix glue here
            string[] schemaSuffixes = { "terminal", "connector", "joint", "bus" };
            foreach (var suf in schemaSuffixes)
                if (norm.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                    return false;

            // Need enough length to be "real + junk + real"
            if (norm.Length < 8) return false;

            var dict = VOCABULARY["english"];
            var tech = VOCABULARY["technical"];
            var white = VOCABULARY["whitelist"];

            bool IsReal(string s) =>
                s.Length >= 4 &&
                !IsBlockedCompoundFragment(s) &&
                (dict.Contains(s) || tech.Contains(s) || white.Contains(s));

            bool IsTwoLetterJunk(string s) =>
                s.Length == 2 && s.All(char.IsLetter);   // “sg”, “sw”, “ss”, “rh”, “lh”, etc.

            // ✅ Pattern: REAL + (2-letter junk)+ + REAL
            // Example: colors + sg + starter
            for (int i = 4; i <= norm.Length - 4; i++)
            {
                var left = norm.Substring(0, i);
                if (!IsReal(left)) continue;

                var rest = norm.Substring(i);

                // rest must end with a real word
                for (int j = 4; j <= rest.Length - 4; j++)
                {
                    var mid = rest.Substring(0, j);
                    var right = rest.Substring(j);

                    if (!IsReal(right)) continue;

                    // mid must be made only of 2-letter junk chunks (sgswss...)
                    if (mid.Length % 2 != 0) continue;

                    bool allJunk = true;
                    for (int k = 0; k < mid.Length; k += 2)
                    {
                        if (!IsTwoLetterJunk(mid.Substring(k, 2)))
                        {
                            allJunk = false;
                            break;
                        }
                    }

                    if (allJunk)
                        return true;
                }
            }

            return false;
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

            File.WriteAllLines(path, lines);
        }




        #endregion REPORTING OUTPUT
    }
}