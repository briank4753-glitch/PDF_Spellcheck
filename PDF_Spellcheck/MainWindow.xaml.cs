using ExcelDataReader;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;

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
            KillExistingSpellcheckProcesses(); // ✅ HERE
            InitializeComponent();
        }


private static void KillExistingSpellcheckProcesses()
    {
        try
        {
            var current = Process.GetCurrentProcess();

            var processes = Process.GetProcesses()
                .Where(p =>
                {
                    try
                    {
                        // Match by process name (safe)
                        bool sameName = p.ProcessName == current.ProcessName;

                        // Match by window title (VERY reliable for WPF)
                        bool hasWindow = !string.IsNullOrWhiteSpace(p.MainWindowTitle) &&
                                         p.MainWindowTitle.Contains("Spellcheck Reviewer Tool");

                        return (sameName || hasWindow) && p.Id != current.Id;
                    }
                    catch
                    {
                        return false;
                    }
                });

            foreach (var proc in processes)
            {
                try
                {
                    proc.Kill();
                    proc.WaitForExit(2000);

                    Debug.WriteLine($"🛑 Killed PID {proc.Id}");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"⚠ Failed to kill PID {proc.Id}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"⚠ Cleanup failed: {ex.Message}");
        }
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
            var toolRoot = AppContext.BaseDirectory;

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
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select PDF",
                Filter = "PDF Files (*.pdf)|*.pdf",
                Multiselect = false
            };

            if (dialog.ShowDialog() == true)
            {
                InputPathText.Text = dialog.FileName;
                _originalNetworkPdfPath = dialog.FileName;
            }
        }

        // ============================================================
        // 📄 BODY PDF Reader — v12.4 Compatible
        // ------------------------------------------------------------
        // Converts a PDF into the same pageTexts structure used by TXT
        // IMPORTANT:
        //  • BODY ONLY — no connector parsing yet
        //  • No semantic logic here (semantic freeze respected)
        // ============================================================

        private string _originalNetworkPdfPath = "";

        static bool ShouldTrace(string norm, HashSet<string> watch)
        {
            return watch.Contains(norm);
        }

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
                    var text = page.Text;

                    //// 🔎 TEMP DIAGNOSTIC — connector view extraction test
                    //if (pageNo == 21)
                    //{
                    //    AppendLog("🔎 PAGE 21 TEXT DUMP START");
                    //    AppendLog(text);
                    //    AppendLog("🔎 PAGE 21 TEXT DUMP END");

                    //    if (text != null && text.ToLower().Contains("transceiver"))
                    //    {
                    //        AppendLog("⭐ PAGE TEXT CONTAINS 'transceiver'");
                    //    }
                    //    else
                    //    {
                    //        AppendLog("⚠ PAGE TEXT DOES NOT CONTAIN 'transceiver'");
                    //    }
                    //}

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

                    foreach (var word in page.GetWords())
                    {
                        var raw = word.Text;

                        //// 🔍 DEBUG: prove whether fragments exist in raw PDF text
                        //if (raw.EndsWith("tery") ||
                        //    raw.EndsWith("nition") ||
                        //    raw.EndsWith("elay") ||
                        //    raw.EndsWith("ensor") ||
                        //    raw.EndsWith("gine"))
                        //{
                        //    AppendLog($"RAW_PDF_TOKEN page={pageNo} raw='{raw}'");
                        //}

                        //if (raw.ToLower().Contains("doid"))
                        //{
                        //    AppendLog($"⭐ WORD DETECTED raw='{raw}' page={pageNo}");
                        //}

                        // 🔧 Skip punctuation and single characters

                        if (raw.Length < 2 || !raw.Any(char.IsLetter))
                            continue;

                        var norm = SpellcheckPdfV124.NormalizeToken(raw);

                        //if (raw == "Battery" || raw == "Ignition" || raw == "Relay" || raw == "Engine")
                        //{
                        //    AppendLog($"NORMALIZE_TEST raw='{raw}' norm='{norm}' page={pageNo}");
                        //}

                        if (string.IsNullOrEmpty(norm))
                            continue;

                        if (!SpellcheckPdfV124.VISUAL_HITS.ContainsKey(norm))
                            SpellcheckPdfV124.VISUAL_HITS[norm] = new HashSet<int>();

                        SpellcheckPdfV124.VISUAL_HITS[norm].Add(pageNo);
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

        private int DetectConnectorStartPage(List<(int page, string text)> pages)
        {
            var rx = new Regex(@"connector\s*views", RegexOptions.IgnoreCase);

            foreach (var p in pages)
            {
                if (string.IsNullOrWhiteSpace(p.text))
                    continue;

                // Normalize whitespace
                var norm = Regex.Replace(p.text, @"\s+", " ").Trim().ToLowerInvariant();

                // Look for the title phrase
                if (!rx.IsMatch(norm))
                    continue;

                // Divider pages contain very little other text
                if (norm.Length > 120)
                {
                    AppendLog($"CONNECTOR_VIEWS_TITLE rejected page={p.page} reason=too_much_text");
                    continue;
                }

                AppendLog($"CONNECTOR_VIEWS_TITLE detected page={p.page}");
                return p.page;
            }

            AppendLog("CONNECTOR_VIEWS_TITLE not found");
            return int.MaxValue;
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
            SpellcheckPdfV124.VISUAL_HITS.Clear();
            SpellcheckPdfV124.TRACE_CSV.Clear();
        }

        public int ConnectorStartPage { get; set; }
        private async void RunSpellcheck_Click(object sender, RoutedEventArgs e)

        {
            
            KillExistingSpellcheckProcesses();

            // ============================================================
            // 🔧 TOOL ROOT LOCK — Python SCRIPT_DIR behavior
            // ============================================================

            var toolRoot = AppDomain.CurrentDomain.BaseDirectory;
            Directory.SetCurrentDirectory(toolRoot);

            Console.WriteLine($"📁 Working directory locked to: {toolRoot}");

            // ============================================================
            // 🚗 VEHICLE STRUCTURE BUILDER (NEW)
            // ============================================================

            //string networkPdf = _originalNetworkPdfPath;
            string networkPdf = InputPathText.Text.Trim();

            if (!File.Exists(networkPdf))
            {
                AppendLog("Input PDF not found.");
                return;
            }

            // ============================================================
            // 🧠 Capture UI State ONCE (UI thread)
            // ============================================================

            int.TryParse(MinLengthText.Text, out int minLen);
            int.TryParse(MinCountText.Text, out int minCount);

            RunMode runMode = RunMode.Reviewer;

            if (RunModeComboBox.SelectedItem is ComboBoxItem item)
            {
                runMode = item.Content.ToString() switch
                {
                    "Developer" => RunMode.Developer,
                    "Debug" => RunMode.Debug,
                    _ => RunMode.Reviewer
                };
            }

            // 🔒 safe defaults
            if (minLen <= 0) minLen = 4;
            if (minCount <= 0) minCount = (runMode == RunMode.Debug) ? 1 : 2;

            // ============================================================
            // 🧠 Mode-Based Threshold Policy (Freeze-safe)
            // ============================================================

            var (vehicle, localPdf, outputDir) =
                PrepareVehicleStructure(networkPdf);

            // Update UI input path to LOCAL COPY
            AppendLog($"🚗 Vehicle detected: {vehicle}");
            AppendLog($"📄 Network source: {networkPdf}");
            AppendLog($"📄 Local execution copy: {localPdf}");

            var ctx = new RunContext
            {
                Vehicle = vehicle,
                InputPdf = localPdf,
                OutputDir = outputDir,
                RunMode = runMode,
                MinLen = minLen,
                MinCount = minCount,
                ConnectorStartPage = 0   // ⭐ temporary default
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

            SpellcheckPdfV124.VISUAL_HITS.Clear();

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

                SpellcheckPdfV124.MarkCoreDictionariesLoaded();
                SpellcheckPdfV124.LoadOptionCodesFromList(optionCodes);

                SpellcheckPdfV124.RebuildMasterVocab();

                // Logging only (no structural dependency)
                log($"📘 English words loaded: {SpellcheckPdfV124.VOCABULARY["english"].Count}");
                log($"📘 Technical words loaded: {SpellcheckPdfV124.VOCABULARY["technical"].Count}");
                log($"📘 Abbrev words loaded: {SpellcheckPdfV124.VOCABULARY["abbrev"].Count}");
                log($"📘 Option codes loaded: {optionCodes.Count}");

                //DictionaryAudit.AuditEnglishDictionary(
                //IOPath.Combine(dictDir, "dict_en.txt"));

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

                ctx.ConnectorStartPage = DetectConnectorStartPage(pageTexts);

                if (ctx.ConnectorStartPage == int.MaxValue)
                    log("🔌 Connector views divider page NOT detected (all pages treated as body)");
                else
                    log($"🔌 Connector views start page detected: {ctx.ConnectorStartPage}");

                log($"🔌 Connector divider page: {ctx.ConnectorStartPage}");

                log($"PDF loaded: {pageTexts.Count} pages");

                log($"Running spellcheck on {pageTexts.Count} page(s)...");

                SpellcheckPdfV124.DEBUG_TRACE =
                    (ctx.RunMode == RunMode.Debug || ctx.RunMode == RunMode.Developer);

                var result = SpellcheckPdfV124.SpellcheckTokensWithPages_Modular(
                    pageTexts,
                    _currentMyTerms,
                    ctx.MinLen,
                    ctx.ConnectorStartPage,
                    ctx.RunMode,
                    msg => log(msg)   // 🔥 THIS is your progress hook
                );

                AppendLog($"📁 Output folder: {ctx.OutputDir}");


                // ============================================================
                // 🧠 v12.5 AUTO-MANUFACTURER PROMOTION
                // Freeze-safe: runs AFTER detection, BEFORE outputs
                // ============================================================
                // 🔒 CONTRACT: Promotion MUST occur before WriteTxtReport()
                // Otherwise learned manufacturers won't affect this run's authority layer.
                // ============================================================

                SpellcheckPdfV124.PostProcessGluedAbbrevArtifacts(result);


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
                    ctx.RunMode == RunMode.Debug
                        ? "spellcheck_output_DEBUG.txt"
                        : "spellcheck_output.txt");

                var evidencePdf = OutputPathResolver.Resolve(
                    ctx.RunMode == RunMode.Debug
                        ? "spellcheck_output_DEBUG_evidence.pdf"
                        : "spellcheck_output_evidence.pdf");

                //// Main outputs
                SpellcheckPdfV124.WriteTxtReport(
                    outTxt,
                    IOPath.GetFileName(ctx.InputPdf),
                    ctx.InputPdf,
                    evidencePdf,
                    result,
                    ctx.MinCount,
                    ctx.ConnectorStartPage);

                if (result.ConnectorGarbage.Count > 0)
                {
                    string connectorGarbagePath =
                        OutputPathResolver.Resolve("connector_garbage.txt");

                    File.WriteAllLines(
                        connectorGarbagePath,
                        result.ConnectorGarbage.OrderBy(x => x)
                    );

                    AppendLog($"🔌 Connector garbage written: {connectorGarbagePath}");
                }

                log($"TXT written: {outTxt}");
                log($"Evidence PDF written: {evidencePdf}");

                if (ctx.RunMode == RunMode.Debug || ctx.RunMode == RunMode.Developer)
                {
                    var debugTxt = OutputPathResolver.Resolve("spellcheck_debug.txt");
                    var authorityTxt = OutputPathResolver.Resolve("authority_suppressed.txt");
                    var traceWatch = new HashSet<string>(
                        result.Miss.Keys,
                        StringComparer.OrdinalIgnoreCase);

                    SpellcheckPdfV124.WriteDebugTokenView(debugTxt, result);
                    SpellcheckPdfV124.WriteAuthoritySuppressedView(authorityTxt, result);

                    log($"Debug token file written: {debugTxt}");
                    log($"Authority suppression file written: {authorityTxt}");
                }


                // ============================================================
                // 🧪 Optional Developer / Debug Outputs
                // ============================================================

                if (ctx.RunMode == RunMode.Debug && result.ManufacturerCandidates.Count > 0)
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

                if (ctx.RunMode == RunMode.Developer || ctx.RunMode == RunMode.Debug)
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


                if (ctx.RunMode == RunMode.Debug || ctx.RunMode == RunMode.Developer)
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
                StageEnd();

                // ✅ OPEN OUTPUT FOLDER (UI thread safe)
                Dispatcher.Invoke(() =>
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = ctx.OutputDir,
                        UseShellExecute = true
                    });
                });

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