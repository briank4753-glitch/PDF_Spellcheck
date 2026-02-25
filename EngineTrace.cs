namespace PDF_Spellcheck
{
    // ============================================================
    // 🧠 ENGINE TRACE MODULE — v12.5 FREEZE SAFE
    // ------------------------------------------------------------
    // Holds ALL TRACE and TRACE_CSV logic.
    // No semantic behavior allowed here.
    // ============================================================

    public static partial class SpellcheckPdfV124
    {
        public static bool DEBUG_TRACE = false;

        public static readonly List<string> TRACE_LOG = new();
        public static readonly List<string> TRACE_CSV = new();

        public static void Trace(string msg)
        {
            if (!DEBUG_TRACE) return;
            TRACE_LOG.Add(msg);
        }

        public static void TraceCSV(
            string stage,
            string idType,
            string token,
            string classification,
            string detail)
        {
            TRACE_CSV.Add(
                $"{stage},{idType},{token},{classification},{detail}");
        }
    }
}