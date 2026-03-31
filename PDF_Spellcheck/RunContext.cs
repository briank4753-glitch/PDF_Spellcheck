namespace PDF_Spellcheck
{
    public class RunContext
    {
        public string Vehicle { get; init; } = "";
        public string InputPdf { get; init; } = "";
        public string OutputDir { get; init; } = "";

        public RunMode RunMode { get; set; }

        public int MinLen { get; init; }
        public int MinCount { get; init; }

        // Future-proof flags (no behavior yet)
        public bool ConnectorViewMode { get; init; } = false;
        public bool LearningTelemetry { get; init; } = true;
        public int ConnectorStartPage { get; set; }   // ⭐ add this
    }
}
