using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace PDF_Spellcheck
{
    /// <summary>
    /// ============================================================
    /// 🔌 CONNECTOR NAMESPACE CLASSIFIER
    /// Tier-0 Structural Authority (v12.4+ safe)
    ///
    /// Purpose:
    /// Detect Nissan connector-family tokens BEFORE spellcheck logic.
    /// These are schema identifiers — not spelling words.
    ///
    /// Freeze-Safe:
    /// ✔ Classification only
    /// ✔ No suppression
    /// ✔ No mutation of tokens
    /// ============================================================
    /// </summary>
    internal static class ConnectorNamespaceClassifier
    {
        // 👇 START SMALL — you will grow this automatically later
        private static readonly string[] CONNECTOR_PREFIXES =
        {
            "TH",
            "RH",
            "NS",
            "EO",
            "MO",
            "HS",
            "HSDO",
            "TKO",
            "NH",
            "GT",
            "ROSENBERGER",
            "SUMITOMO",
            "TYCO",
            "RENAULT"
        };

        // Structural connector pattern:
        // 2–5 uppercase letters followed by digits or hyphen families
        private static readonly Regex CONNECTOR_SHAPE =
            new Regex(@"^[A-Z]{2,6}[A-Z0-9\-_/]+$", RegexOptions.Compiled);

        public static bool LooksLikeConnectorNamespace(string norm)
        {
            if (string.IsNullOrWhiteSpace(norm))
                return false;

            if (norm.Length < 5)
                return false;

            // Must match structural shape
            if (!CONNECTOR_SHAPE.IsMatch(norm))
                return false;

            foreach (var prefix in CONNECTOR_PREFIXES)
            {
                if (norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
