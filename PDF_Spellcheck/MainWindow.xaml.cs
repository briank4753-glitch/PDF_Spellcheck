using ExcelDataReader;
using Microsoft.Win32;
using Microsoft.WindowsAPICodePack.Dialogs;
using System;
using System.Collections.Generic;
// <-- Added to resolve System.Windows.Forms namespace

using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.Windows.Threading;
using UglyToad.PdfPig;
using IOPath = System.IO.Path;
using MediaBrushes = System.Windows.Media.Brushes;


// Note: This file uses the SpellcheckPdfV124 static class added to the project.

namespace PDF_Spellcheck
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>

    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
        }

        private static (string vehicle, string inputPdf, string outputDir)
    PrepareVehicleStructure(string networkPdfPath)
        {
            // Extract vehicle folder from:
            // ...\VEHICLE\_composition\esm\schematics.pdf

            var esmDir = IOPath.GetDirectoryName(networkPdfPath)!;
            var compDir = Directory.GetParent(esmDir)!.FullName;
            var vehicleDir = Directory.GetParent(compDir)!.Name;

            // Local workspace root
            var userRoot = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var toolRoot = IOPath.Combine(userRoot, "PDF_Spellcheck");

            var inputDir = IOPath.Combine(toolRoot, "input", vehicleDir);
            var outputDir = IOPath.Combine(toolRoot, "output", vehicleDir);

            Directory.CreateDirectory(inputDir);
            Directory.CreateDirectory(outputDir);

            // Copy to local input
            var localPdf = IOPath.Combine(inputDir, "schematics.pdf");
            File.Copy(networkPdfPath, localPdf, overwrite: true);

            return (vehicleDir, localPdf, outputDir);
        }

        private void BrowseInput_Click(object sender, RoutedEventArgs e)
        {
            var file = DialogService.PickFile("PDF files (*.pdf)|*.pdf|Text files (*.txt)|*.txt|All files (*.*)|*.*");
            if (!string.IsNullOrEmpty(file))
                InputPathText.Text = file;
        }


        private void BrowseOutput_Click(object sender, RoutedEventArgs e)
        {
            var folder = DialogService.PickFolder();
        }

        // ============================================================
        // 📄 BODY PDF Reader — v12.4 Compatible
        // ------------------------------------------------------------
        // Converts a PDF into the same pageTexts structure used by TXT
        // IMPORTANT:
        //  • BODY ONLY — no connector parsing yet
        //  • No semantic logic here (semantic freeze respected)
        // ============================================================

        private List<(int page, string text)> ReadPdfAsPages(string pdfPath)
        {
            var pages = new List<(int, string)>();

            // ============================================================
            // ⏱ ETA Observer — Freeze-Safe (UI only, no semantic impact)
            // ============================================================
            var startTime = DateTime.Now;
            int pagesProcessed = 0;

            using (var document = PdfDocument.Open(pdfPath))
            {
                int totalPages = document.NumberOfPages;
                int pageNo = 1;

                foreach (var page in document.GetPages())
                {
                    // ============================================================
                    // 📊 BODY Progress Indicator (Observer Only — Freeze Safe)
                    // ============================================================
                    pagesProcessed++;

                    if (pageNo % 10 == 0 || pageNo == 1 || pageNo == totalPages)
                    {
                        var elapsed = DateTime.Now - startTime;

                        double avgSecondsPerPage =
                            pagesProcessed > 0 ? elapsed.TotalSeconds / pagesProcessed : 0;

                        int remainingPages = totalPages - pagesProcessed;

                        var eta = TimeSpan.FromSeconds(avgSecondsPerPage * remainingPages);

                        AppendLog(
                            $"📄 Reading PDF page {pageNo}/{totalPages} " +
                            $"| ETA {eta:mm\\:ss}"
                        );
                    }

                    var text = page.Text;

                    // ============================================================
                    // 👁 VISUAL HIT DETECTION — PdfPig Extraction Observer
                    // Freeze-safe: no semantic impact
                    // ============================================================

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var matches = Regex.Matches(text, @"[A-Za-z0-9]+");

                        foreach (Match m in matches)
                        {
                            var raw = m.Value;
                            var norm = SpellcheckPdfV124.NormalizeToken(raw);

                            if (string.IsNullOrEmpty(norm))
                                continue;

                            if (!SpellcheckPdfV124.VISUAL_HITS.ContainsKey(norm))
                                SpellcheckPdfV124.VISUAL_HITS[norm] = new HashSet<int>();

                            SpellcheckPdfV124.VISUAL_HITS[norm].Add(pageNo);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        pages.Add((pageNo, text));
                    }

                    pageNo++;
                }
            }

            AppendLog($"PDF pages loaded: {pages.Count}");
            return pages;
        }

        public static HashSet<string> LoadOptionCodes(string path)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!File.Exists(path))
                return result;

            System.Text.Encoding.RegisterProvider(
                System.Text.CodePagesEncodingProvider.Instance);

            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = ExcelDataReader.ExcelReaderFactory.CreateReader(stream);

            var ds = reader.AsDataSet();
            var table = ds.Tables[0];

            foreach (System.Data.DataRow row in table.Rows)
            {
                var cell = row[0]?.ToString()?.Trim();

                if (!string.IsNullOrWhiteSpace(cell) &&
                    cell.All(char.IsLetter) &&
                    cell.Length <= 6)
                {
                    result.Add(cell.ToLowerInvariant());
                }
            }

            return result;
        }

        private void LoadDictEn_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog() { Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*" };
            if (dlg.ShowDialog() == true)
            {
                try
                {
                    SpellcheckPdfV124.LoadWordList(dlg.FileName, "english");
                    AppendLog($"Loaded english dictionary: {dlg.FileName}");
                }
                catch (Exception ex)
                {
                    AppendLog($"Failed to load english dictionary: {ex.Message}");
                }
            }
        }

        private void LoadDictTech_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog() { Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*" };
            if (dlg.ShowDialog() == true)
            {
                try
                {
                    SpellcheckPdfV124.LoadWordList(dlg.FileName, "technical");
                    AppendLog($"Loaded technical dictionary: {dlg.FileName}");
                }
                catch (Exception ex)
                {
                    AppendLog($"Failed to load technical dictionary: {ex.Message}");
                }
            }
        }

        private HashSet<string> _currentMyTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void LoadMyTerms_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog() { Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*" };
            if (dlg.ShowDialog() == true)
            {
                try
                {
                    var terms = File.ReadAllLines(dlg.FileName).Select(l => l.Split('#')[0].Trim()).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.ToLowerInvariant()).ToHashSet();
                    // store both raw and normalized forms as Python did
                    var allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var t in terms)
                    {
                        allow.Add(t);
                        allow.Add(SpellcheckPdfV124.NormalizeToken(t));
                    }
                    // place into VOCABULARY under a temporary key to be consumed
                    _currentMyTerms = allow;

                    AppendLog($"Loaded whitelist: {dlg.FileName} ({allow.Count} entries)");
                }
                catch (Exception ex)
                {
                    AppendLog($"Failed to load whitelist: {ex.Message}");
                }
            }
        }

        private async void RunSpellcheck_Click(object sender, RoutedEventArgs e)
        {
            // ============================================================
            // 🔧 TOOL ROOT LOCK — Python SCRIPT_DIR behavior
            // ============================================================

            var toolRoot = AppDomain.CurrentDomain.BaseDirectory;
            Directory.SetCurrentDirectory(toolRoot);

            Console.WriteLine($"📁 Working directory locked to: {toolRoot}");

            // ============================================================
            // 🚗 VEHICLE STRUCTURE BUILDER (NEW)
            // ============================================================

            string networkPdf = InputPathText.Text?.Trim() ?? "";

            if (!File.Exists(networkPdf))
            {
                AppendLog("Input PDF not found.");
                return;
            }

            // ============================================================
            // 🧠 Capture UI State ONCE (UI thread)
            // ============================================================

            string input = InputPathText.Text?.Trim() ?? "";
            int.TryParse(MinLengthText.Text, out int minLen);
            int.TryParse(MinCountText.Text, out int minCount);
            string runMode = GetRunMode();

            // ============================================================
            // 🧠 Mode-Based Threshold Policy (Freeze-safe)
            // ============================================================

            if (minLen <= 0) minLen = 4;

            if (runMode == "Debug")
                minCount = 1;
            else if (minCount <= 0)
                minCount = 2;

            var (vehicle, localPdf, outputDir) =
                PrepareVehicleStructure(networkPdf);

            // Update UI input path to LOCAL COPY
            InputPathText.Text = localPdf;
            AppendLog($"🚗 Vehicle detected: {vehicle}");
            AppendLog($"📄 Local input: {localPdf}");
            AppendLog($"📁 Output folder: {outputDir}");

            var ctx = new RunContext
            {
                Vehicle = vehicle,
                InputPdf = localPdf,
                OutputDir = outputDir,
                RunMode = runMode,
                MinLen = minLen,
                MinCount = minCount
            };

            OutputPathResolver.Initialize(ctx.OutputDir);   // ⭐ ADD THIS
            AppendLog($"📁 Resolver root locked: {OutputPathResolver.Root}");

            // ============================================================
            // 🚀 Run engine on background thread
            // ============================================================

            await Task.Run(() => RunSpellcheck(ctx));
        }

        private void RunSpellcheck(RunContext ctx)
        {
            Action<string> log = msg => AppendLog(msg);

            log("⚠ DEV BRANCH ACTIVE — experimental logic enabled");
            log("🔥 RunSpellcheck() entered");
            log("🧠 Mode: BODY TEXT ONLY (no table segmentation)");
            log($"🎯 Run Mode: {ctx.RunMode}");

            // 🧪 Threshold observer (NO semantic impact)
            log($"🧪 Threshold Policy → runMode={ctx.RunMode} minCount={ctx.MinCount} minLen={ctx.MinLen}");

            try
            {
                // ============================================================
                // 🌐 SHARED DICTIONARY ROOT — WD Team Authority
                // ============================================================

                //string bootstrapRoot =
                //    @"\\tgsh-nissan-fs\NumberedFolders\09-WD_Team\WD_Spellcheck_Dictionary";

                //log($"🌐 Dictionary root: {bootstrapRoot}");

                // ============================================================
                // 🌐 SHARED DICTIONARY ROOT — WD Team Authority
                // ============================================================

                string dictionaryRoot =
                    @"\\tgsh-nissan-fs\NumberedFolders\09-WD_Team\WD_Spellcheck_Dictionary";

                string dictDir = IOPath.Combine(dictionaryRoot, "dictionaries");

                log($"🌐 Dictionary root: {dictionaryRoot}");
                log($"📂 Checking dictionary folder: {dictDir}");
                log($"📂 Exists? {Directory.Exists(dictDir)}");

                // ------------------------------------------------------------
                // 📘 Load dictionaries (network authority)
                // ------------------------------------------------------------

                TryLoadDict(IOPath.Combine(dictDir, "dict_en.txt"), "english");
                TryLoadDict(IOPath.Combine(dictDir, "dict_tech.txt"), "technical");
                TryLoadDict(IOPath.Combine(dictDir, "dict_abbrev.txt"), "abbrev");
                TryLoadDict(IOPath.Combine(dictDir, "whitelist.txt"), "whitelist");

                var optionCodes = LoadOptionCodes(
                    @"P:\Wiring Diagram Info\Author Package\Option tag list\Option Tag List.xls");

                if (!SpellcheckPdfV124.VOCABULARY.ContainsKey("abbrev"))
                {
                    SpellcheckPdfV124.VOCABULARY["abbrev"] =
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                SpellcheckPdfV124.OPTION_CODES.Clear();

                foreach (var code in optionCodes)
                    SpellcheckPdfV124.OPTION_CODES.Add(code);

                log($"📘 Option codes loaded: {optionCodes.Count}");

                SpellcheckPdfV124.RebuildMasterVocab();

                var dictEn = SpellcheckPdfV124.VOCABULARY.ContainsKey("english") ? SpellcheckPdfV124.VOCABULARY["english"] : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var dictTech = SpellcheckPdfV124.VOCABULARY.ContainsKey("technical") ? SpellcheckPdfV124.VOCABULARY["technical"] : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var myTerms = _currentMyTerms;
                var dictAbbrev = SpellcheckPdfV124.VOCABULARY.ContainsKey("abbrev") ? SpellcheckPdfV124.VOCABULARY["abbrev"] : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                log($"📘 English words loaded: {dictEn.Count}");
                log($"📘 Technical words loaded: {dictTech.Count}");
                log($"📘 Abbrev words loaded: {dictAbbrev.Count}");

                // ============================================================
                // 📄 PDF BODY EXTRACTION (v12.4 Body Stage)
                // ============================================================

                if (!File.Exists(ctx.InputPdf) || IOPath.GetExtension(ctx.InputPdf).ToLowerInvariant() != ".pdf")
                {
                    log("Input must be a PDF.");
                    return;
                }

                log("⏳ Preparing PDF...");

                var pageTexts = ReadPdfAsPages(ctx.InputPdf);

                log($"PDF loaded: {pageTexts.Count} pages");

                log($"Running spellcheck on {pageTexts.Count} page(s)...");

                var masterDict = new HashSet<string>(dictEn, StringComparer.OrdinalIgnoreCase);
                masterDict.UnionWith(dictTech);
                masterDict.UnionWith(dictAbbrev);
                masterDict.UnionWith(SpellcheckPdfV124.VOCABULARY["whitelist"]);

                SpellcheckPdfV124.DEBUG_TRACE = (ctx.RunMode == "Debug");

                var result = SpellcheckPdfV124.SpellcheckTokensWithPages(
                    pageTexts,
                    masterDict,
                    myTerms,
                    ctx.MinLen,
                    msg => log(msg));

                // ============================================================
                // 🧠 v12.5 AUTO-MANUFACTURER PROMOTION
                // Freeze-safe: runs AFTER detection, BEFORE outputs
                // ============================================================
                // 🔒 CONTRACT: Promotion MUST occur before WriteTxtReport()
                // Otherwise learned manufacturers won't affect this run's authority layer.
                // ============================================================

                var pathToDictTechTxt = IOPath.Combine(dictDir, "dict_tech.txt");

                SpellcheckPdfV124.AutoPromoteManufacturers(
                    result,
                    pathToDictTechTxt);

                // ============================================================
                // 📊 BODY Diagnostics — Observer Only (Semantic Freeze Safe)
                // ============================================================
                log($"BODY tokens scanned: {result.TokenDecisions.Count}");
                log($"BODY unique survivors: {result.Miss.Count}");

                if (string.IsNullOrWhiteSpace(ctx.OutputDir))
                    throw new Exception("OutputDir resolved empty before write.");

                Directory.CreateDirectory(ctx.OutputDir);

                // Output paths (resolver-authoritative)
                var outTxt = OutputPathResolver.Resolve(
                    ctx.RunMode == "Debug"
                        ? "spellcheck_output_DEBUG.txt"
                        : "spellcheck_output.txt");

                var evidencePdf = OutputPathResolver.Resolve(
                    ctx.RunMode == "Debug"
                        ? "spellcheck_output_DEBUG_evidence.pdf"
                        : "spellcheck_output_evidence.pdf");

                // Main outputs
                SpellcheckPdfV124.WriteTxtReport(
                    outTxt,
                    IOPath.GetFileName(ctx.InputPdf),
                    ctx.InputPdf,
                    evidencePdf,
                    result,
                    ctx.MinCount);

                log($"TXT written: {outTxt}");
                log($"Evidence PDF written: {evidencePdf}");

                if (ctx.RunMode == "Debug")
                {
                    var debugTxt = OutputPathResolver.Resolve("spellcheck_debug.txt");
                    var debugEvidencePdf = OutputPathResolver.Resolve("spellcheck_debug_evidence.pdf");

                    SpellcheckPdfV124.WriteTxtReport(
                        debugTxt,
                        IOPath.GetFileName(ctx.InputPdf),
                        ctx.InputPdf,
                        debugEvidencePdf,
                        result,
                        1);

                    log($"Debug TXT written: {debugTxt}");
                    log($"Debug Evidence PDF written: {debugEvidencePdf}");

                    var internalLog = OutputPathResolver.Resolve("internal_trace.txt");
                    SpellcheckPdfV124.WriteInternalTrace(internalLog);
                    log($"Internal trace written: {internalLog}");
                    log($"📁 FINAL OUTPUT DIR: {ctx.OutputDir}");
                }


                // ============================================================
                // 🧪 Optional Developer / Debug Outputs
                // ============================================================

                if (ctx.RunMode == "Debug" && result.ManufacturerCandidates.Count > 0)
                {
                    var learnPath = OutputPathResolver.Resolve("learned_manufacturers.txt");

                    File.WriteAllLines(
                        learnPath,
                        result.ManufacturerCandidates
                            .OrderBy(x => x)
                            .Select(x => x.ToUpperInvariant())
                    );

                    log($"🔌 Learned manufacturer candidates: {learnPath}");
                }

                if (ctx.RunMode == "Developer" || ctx.RunMode == "Debug")
                {
                    var debugCsv = OutputPathResolver.Resolve("debug_tokens.csv");
                    //SpellcheckPdfV124.WriteDebugCsv(debugCsv, result);
                    log("Developer debug CSV written.");

                    // 🔍 ZERO MATCH AUDIT — Connector Cleanup Staging
                    var zeroAudit = OutputPathResolver.Resolve("zero_match_audit.txt");

                    SpellcheckPdfV124.WriteZeroMatchAudit(
                        zeroAudit,
                        result,
                        SpellcheckPdfV124.VISUAL_HITS
                    );
                    log($"Zero match audit written: {zeroAudit}");
                }

                Stage("AUTHORITY SUMMARY");

                StageLine("SchemaGlue", SpellcheckPdfV124.AUTH_SCHEMA_GLUE);
                StageLine("StopwordGlue", SpellcheckPdfV124.AUTH_STOPWORD_GLUE);
                StageLine("SafeCompound", SpellcheckPdfV124.AUTH_SAFE_COMPOUND);
                StageLine("StructuralSuppress", SpellcheckPdfV124.AUTH_STRUCTURAL_SUPPRESS);
                StageLine("GluedAbbrev", SpellcheckPdfV124.AUTH_GLUED_ABBREV);
                StageLine("Tier0Bypass", SpellcheckPdfV124.AUTH_TIER0_BYPASS);

                StageEnd();


                if (ctx.RunMode == "Debug" || ctx.RunMode == "Developer")
                {
                    File.WriteAllLines(
                        OutputPathResolver.Resolve("trace_debug.csv"),
                        new[] { "stage,idType,token,classification,detail" }
                           .Concat(SpellcheckPdfV124.TRACE_CSV)
                    );

                    log("Structured TRACE CSV written.");

                    Stage("LEARNING SUMMARY");

                    StageLine("Namespace High", result.ManufacturerNamespaceHits
                        .Count(kv => kv.Value >= SpellcheckPdfV124.ManufacturerHighConfidenceThreshold));

                    StageLine("Namespace Low", result.ManufacturerNamespaceHits
                        .Count(kv => kv.Value < SpellcheckPdfV124.ManufacturerHighConfidenceThreshold));

                    StageLine("Total Learned", result.ManufacturerNamespaceHits.Count);

                    StageEnd();
                }

                // ============================================================
                // 🧊 FINAL ENGINE FOOTER — presentation only
                // ============================================================
                Stage("IDLE");
                StageSuccess("Engine stabilized — ready for next run");
                StageEnd(); ;

            }
            catch (Exception ex)
            {
                log($"Error during spellcheck: {ex.Message}");
            }
        }
        private void TryLoadDict(string path, string bucket)
        {
            if (File.Exists(path))
            {
                SpellcheckPdfV124.LoadWordList(path, bucket);
                AppendLog($"Auto-loaded {bucket}: {path}");
            }
        }
        // ============================================================
        // 🧠 Capture Run Mode (UI → Pipeline)
        // Safe: reads UI once, no semantic impact
        // ============================================================
        private string GetRunMode()
        {
            if (RunModeComboBox?.SelectedItem is ComboBoxItem item)
                return item.Content?.ToString() ?? "Reviewer";

            return "Reviewer";
        }

        // ============================================================
        // 🎛 CONSOLE STAGE RENDERER — v12.5 Aesthetic Layer
        // Presentation only — ZERO engine impact
        // ============================================================

        private string _currentStageTheme = "";

        private void Stage(string title)
        {
            AppendLog("");
            AppendLog("──────────────────────────────────────────────────");

            _currentStageTheme = title.ToUpperInvariant();
            AppendLog($"🧭 {title}");
        }

        // ============================================================
        // 🎨 STAGE LINE — Auto-aligned console output
        // Presentation only (NO engine impact)
        // ============================================================

        private const int STAGE_LABEL_WIDTH = 18;

        private void StageLine(string label, int value)
        {
            string padded = label.PadRight(STAGE_LABEL_WIDTH);
            AppendLog($"   ✔ {padded} : {value}");
        }
        private void StageInfo(string text)
        {
            AppendLog($"   • {text}");
        }

        private void StageWarn(string text)
        {
            AppendLog($"   ⚠ {text}");
        }

        private void StageSuccess(string text)
        {
            AppendLog($"   ✔ {text}");
        }

        private void StageEnd()
        {
            AppendLog("──────────────────────────────────────────────────");
        }
        private void AppendLog(string line)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var doc = LogTextBox.Document;
                Paragraph p = new Paragraph();
                p.Margin = new Thickness(0);   // 🚫 stop double spacing

                System.Windows.Documents.Run run = new System.Windows.Documents.Run(line)
                {
                    FontSize = 13.5,     // ← try 13.5 or 14 for a clean dev-console look
                    FontFamily = new System.Windows.Media.FontFamily("Consolas") // optional but looks AMAZING here
                };

                // ==========================================================
                // 🎨 SIMPLE COLOR RULES — Observer only
                // ==========================================================

                System.Windows.Media.Brush color = MediaBrushes.Black;

                // ----------------------------------------------------------
                // 🎨 STAGE COLOR THEMES (v12.5 aesthetic layer)
                // ----------------------------------------------------------

                if (_currentStageTheme.Contains("AUTHORITY"))
                    color = MediaBrushes.DarkOrange;

                else if (_currentStageTheme.Contains("LEARNING"))
                    color = MediaBrushes.DeepSkyBlue;

                else if (_currentStageTheme.Contains("PROMOTION"))
                    color = MediaBrushes.SeaGreen;

                else if (_currentStageTheme.Contains("IDLE"))
                    color = MediaBrushes.DimGray;


                // ----------------------------------------------------------
                // 🔧 Explicit line overrides (HIGH PRIORITY)
                // ----------------------------------------------------------

                if (line.StartsWith("🧭"))
                {
                    color = MediaBrushes.DarkSlateBlue;
                    run.FontWeight = FontWeights.Bold;
                }
                else if (line.StartsWith("─"))
                {
                    color = MediaBrushes.DimGray;
                }
                else if (line.StartsWith("🔥") || line.StartsWith("Error"))
                {
                    color = MediaBrushes.Red;
                }
                else if (line.StartsWith("✔") || line.Contains("complete"))
                {
                    color = MediaBrushes.Green;
                }
                else if (line.StartsWith("📄") || line.StartsWith("🔍"))
                {
                    color = MediaBrushes.SteelBlue;
                }
                else if (line.StartsWith("🧪") || line.StartsWith("🧠"))
                {
                    color = MediaBrushes.DarkOrange;
                }

                run.Foreground = color;

                p.Inlines.Add(run);
                doc.Blocks.Add(p);

                LogTextBox.ScrollToEnd();
            }));
        }
    }
}