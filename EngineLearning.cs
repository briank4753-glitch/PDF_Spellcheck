namespace PDF_Spellcheck
{
    // ============================================================
    // 🔌 ENGINE LEARNING MODULE — v12.5
    // Auto-manufacturer learning & promotion.
    // Detection-free, semantic-safe.
    // ============================================================

    public static partial class SpellcheckPdfV124
    {
        public static void AutoPromoteManufacturers(
            SpellcheckResult result,
            string dictTechPath,
            int minCount = 5)
        {
            if (!File.Exists(dictTechPath))
                return;

            var existing = VOCABULARY["technical"];

            var toPromote =
                result.ManufacturerCounts
                    .Where(kv => kv.Value >= minCount)
                    .Select(kv => kv.Key)
                    .Where(token =>
                    {
                        if (existing.Contains(token))
                            return false;

                        int count = result.ManufacturerCounts[token];
                        return token.Length >= 5 || count >= 10;
                    })
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();

            if (toPromote.Count == 0)
                return;

            var fileLines = File.ReadAllLines(dictTechPath)
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var t in toPromote)
                fileLines.Add(t);

            File.WriteAllLines(dictTechPath, fileLines.OrderBy(x => x));

            foreach (var t in toPromote)
            {
                // ------------------------------------------------------------
                // 🧠 Learning veto (FREEZE-SAFE)
                // ------------------------------------------------------------
                if (ShouldVetoManufacturerLearning(t, out var vetoReason))
                {
                    Trace($"LEARN_VETO manufacturer '{t}' reason='{vetoReason}'");
                    TraceCSV("LEARN_VETO", "manufacturer", t, vetoReason, "");
                    continue;
                }

                existing.Add(t);

                int votes =
                    result.ManufacturerCounts.TryGetValue(t, out var v)
                        ? v
                        : 0;

                Trace($"AUTO_PROMOTE dict_tech '{t}' votes={votes}");
                TraceCSV(
                    "PROMOTE",
                    "dict_tech",
                    t,
                    $"votes={votes}",
                    "manufacturer_candidate_threshold");
            }
        }

        // ============================================================
        // 🧠 LEARNING VETO — manufacturer promotion guardrails
        // ============================================================
        private static bool ShouldVetoManufacturerLearning(string norm, out string reason)
        {
            reason = "";

            if (string.IsNullOrWhiteSpace(norm))
            {
                reason = "empty";
                return true;
            }

            if (norm.Length < 3)
            {
                reason = "too_short";
                return true;
            }

            int digitCount = norm.Count(char.IsDigit);
            if (digitCount >= 3)
            {
                reason = "digit_heavy";
                return true;
            }

            if (Regex.IsMatch(norm, @"([a-z]\d){2,}", RegexOptions.IgnoreCase))
            {
                reason = "alpha_digit_pattern";
                return true;
            }

            if (LooksLikeLayoutMatrixToken(norm))
            {
                reason = "layout_matrix";
                return true;
            }

            foreach (var stop in STOPWORD_GLUE)
            {
                if (norm.StartsWith(stop) && norm.Length > stop.Length + 2)
                {
                    reason = "stopword_prefix";
                    return true;
                }
            }

            return false;
        }
    }
}