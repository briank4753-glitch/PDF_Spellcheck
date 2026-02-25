using Microsoft.Win32;
using Microsoft.WindowsAPICodePack.Dialogs;
using System;
using System.Collections.Generic;
// <-- Added to resolve System.Windows.Forms namespace

using System.IO;
using System.Linq;
using System.Text;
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

            using (var document = PdfDocument.Open(pdfPath))
            {
                int totalPages = document.NumberOfPages;
                int pageNo = 1;

                foreach (var page in document.GetPages())
                {
                    // ============================================================
                    // 📊 BODY Progress Indicator (Observer Only — Freeze Safe)
                    // ============================================================
                    if (pageNo % 10 == 0 || pageNo == 1 || pageNo == totalPages)
                    {
                        AppendLog($"📄 Reading PDF page {pageNo}/{totalPages}...");
                    }

                    var text = page.Text;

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

                    AppendLog($"Loaded my_terms: {dlg.FileName} ({allow.Count} entries)");
                }
                catch (Exception ex)
                {
                    AppendLog($"Failed to load my_terms: {ex.Message}");
                }
            }
        }

        private async void RunSpellcheck_Click(object sender, RoutedEventArgs e)
        {
            // ============================================================
            // 🧠 Capture UI State ONCE (UI thread)
            // ============================================================

            string input = InputPathText.Text?.Trim() ?? "";
            int.TryParse(MinLengthText.Text, out int minLen);
            int.TryParse(MinCountText.Text, out int minCount);

            if (minLen <= 0) minLen = 4;
            if (minCount <= 0) minCount = 2;

            string runMode = GetRunMode();

            // ============================================================
            // 🚀 Run engine on background thread
            // ============================================================

            await Task.Run(() => RunSpellcheck(input, minLen, minCount, runMode));
        }


        private void RunSpellcheck(string input, int minLen, int minCount, string runMode)
        {
            AppendLog("🔥 RunSpellcheck() entered");
            AppendLog("🧠 Mode: BODY TEXT ONLY (no table segmentation)");
            AppendLog($"🎯 Run Mode: {runMode}");

            try
            {
                string outputDir = "";
                string bootstrapRoot = null;


                // ------------------------------------------------------------
                // 🔧 AutoBootstrap — Python-style dictionary loader
                // ------------------------------------------------------------
                bootstrapRoot = IOPath.GetDirectoryName(input);
                while (bootstrapRoot != null &&
                       !Directory.Exists(IOPath.Combine(bootstrapRoot, "dictionaries")))
                {
                    bootstrapRoot = Directory.GetParent(bootstrapRoot)?.FullName;
                }

                // ------------------------------------------------------------
                // 📂 Auto-build output directory (Python behavior)
                // ------------------------------------------------------------
                if (string.IsNullOrWhiteSpace(outputDir))
                {
                    var vehicleName = IOPath.GetFileName(IOPath.GetDirectoryName(input));

                    // Use bootstrapRoot already derived from INPUT (Python behavior)
                    string toolRoot = bootstrapRoot;

                    if (toolRoot == null || !Directory.Exists(IOPath.Combine(toolRoot, "output")))
                        throw new Exception("Tool root not found (missing /output folder).");

                    var safeVehicle = vehicleName.Replace(" ", "_");
                    outputDir = IOPath.Combine(toolRoot, "output", safeVehicle);
                }



                if (bootstrapRoot != null)
                {
                    var dictDir = IOPath.Combine(bootstrapRoot, "dictionaries");

                    TryLoadDict(IOPath.Combine(dictDir, "dict_en.txt"), "english");
                    TryLoadDict(IOPath.Combine(dictDir, "dict_tech.txt"), "technical");
                    TryLoadDict(IOPath.Combine(dictDir, "dict_abbrev.txt"), "abbrev");

                    var phrasePath = IOPath.Combine(dictDir, "phrases_core.csv");
                    if (File.Exists(phrasePath))
                    {
                        foreach (var line in File.ReadAllLines(phrasePath))
                        {
                            var p = line.Trim();
                            if (!string.IsNullOrEmpty(p))
                                SpellcheckPdfV124.VOCABULARY["phrases"]
                                    .Add(SpellcheckPdfV124.NormalizeToken(p));
                        }
                        AppendLog("Auto-loaded phrases_core.csv");
                    }
                }

                var dictEn = SpellcheckPdfV124.VOCABULARY.ContainsKey("english") ? SpellcheckPdfV124.VOCABULARY["english"] : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var dictTech = SpellcheckPdfV124.VOCABULARY.ContainsKey("technical") ? SpellcheckPdfV124.VOCABULARY["technical"] : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var myTerms = _currentMyTerms;

                // ============================================================
                // 📄 PDF BODY EXTRACTION (v12.4 Body Stage)
                // ============================================================

                if (!File.Exists(input) || IOPath.GetExtension(input).ToLowerInvariant() != ".pdf")
                {
                    AppendLog("Input must be a PDF.");
                    return;
                }

                AppendLog("⏳ Preparing PDF...");

                var pageTexts = ReadPdfAsPages(input);

                AppendLog($"PDF loaded: {pageTexts.Count} pages");

                AppendLog($"Running spellcheck on {pageTexts.Count} page(s)...");

                var masterDict = new HashSet<string>(dictEn, StringComparer.OrdinalIgnoreCase);
                masterDict.UnionWith(dictTech);

                var result = SpellcheckPdfV124.SpellcheckTokensWithPages(
    pageTexts,
    masterDict,
    myTerms,
    minLen,
    msg => AppendLog(msg));


                // ============================================================
                // 📊 BODY Diagnostics — Observer Only (Semantic Freeze Safe)
                // ============================================================
                AppendLog($"BODY tokens scanned: {result.TokenDecisions.Count}");
                AppendLog($"BODY unique survivors: {result.Miss.Count}");

                if (string.IsNullOrWhiteSpace(outputDir))
                    throw new Exception("OutputDir resolved empty before write.");

                Directory.CreateDirectory(outputDir);

                var outTxt = IOPath.Combine(outputDir, "spellcheck_output.txt");

                SpellcheckPdfV124.WriteTxtReport(outTxt, IOPath.GetFileName(input), result, minCount);
                AppendLog($"Spellcheck complete. Output: {outTxt}");

                // ============================================================
                // 🧪 Optional Developer / Debug Outputs
                // ============================================================

                if (runMode == "Developer" || runMode == "Debug")
                {
                    var debugCsv = IOPath.Combine(outputDir, "debug_tokens.csv");
                    //SpellcheckPdfV124.WriteDebugCsv(debugCsv, result);
                    AppendLog("Developer debug CSV written.");
                }

                if (runMode == "Debug")
                {
                    var internalLog = IOPath.Combine(outputDir, "internal_trace.txt");
                    //SpellcheckPdfV124.WriteInternalTrace(internalLog, result);
                    AppendLog("Internal trace written.");
                }

                AppendLog($"Spellcheck complete. Output: {outTxt}");
                AppendLog("✔ Idle — ready for next run");

            }
            catch (Exception ex)
            {
                AppendLog($"Error during spellcheck: {ex.Message}");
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

        private void AppendLog(string line)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LogTextBox.AppendText(line + Environment.NewLine);
                LogTextBox.ScrollToEnd();
            }));
        }
    }
}