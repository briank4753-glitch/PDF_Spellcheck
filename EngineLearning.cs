namespace PDF_Spellcheck
{
    // ============================================================
    // 🔌 ENGINE LEARNING MODULE — v12.5
    // ------------------------------------------------------------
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
                        !existing.Contains(token) &&
                        (
                            token.Length >= 5 ||
                            result.ManufacturerCounts[token] >= 10
                        ))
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
                existing.Add(t);
                Trace($"AUTO_PROMOTE dict_tech '{t}'");
                TraceCSV("PROMOTE", "dict_tech", t, "", "");
            }
        }
    }
}