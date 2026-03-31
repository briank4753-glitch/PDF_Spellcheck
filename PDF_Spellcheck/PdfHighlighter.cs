using iText.IO.Font.Constants;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Annot;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using iText.Kernel.Pdf.Xobject;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Rectangle = iText.Kernel.Geom.Rectangle;

namespace PDF_Spellcheck
{

   public static class PdfHighlighter
    {

        private static string Normalize(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";

            return Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]", "");
        }
        public static void WriteHighlightedPdf(
            string inputPdfPath,
            string outputPdfPath,
            List<ReviewerRow> reviewRows)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outputPdfPath)!);

            // Write to temp first so we never leave a 0 KB "final" file behind
            string tmpPath = outputPdfPath + ".tmp";

            // Make sure temp is not locked
            if (File.Exists(tmpPath))
                File.Delete(tmpPath);

            try
            {
                using var reader = new PdfReader(inputPdfPath);
                using var writer = new PdfWriter(tmpPath);
                using var pdfDoc = new PdfDocument(reader, writer);

                int maxPages = pdfDoc.GetNumberOfPages();
                
                foreach (var row in reviewRows)
                {
                    Console.WriteLine($"Highlight search: {row.Word}");

                    var word = row.Word;
                    
                    if (string.IsNullOrWhiteSpace(row.Word) || string.IsNullOrWhiteSpace(row.Pages))
                        continue;

                    foreach (var pageStr in row.Pages.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!int.TryParse(pageStr.Trim(), out int pageNum))
                            continue;

                        if (pageNum < 1 || pageNum > maxPages)
                            continue;

                        var page = pdfDoc.GetPage(pageNum);

                        // If your FindLiteralChunkRects is still MVP, keep it.
                        // Important: do NOT swallow exceptions at the document level.

                        Console.WriteLine($"Highlight search: {row.Word}");
                        var rects = FindLiteralChunkRects(page, row.Word.ToLowerInvariant());

                        Console.WriteLine($"RECT_MATCH word='{row.Word}' page={pageNum} hits={rects.Count}");

                        if (rects.Count == 0)
                        {
                            Console.WriteLine($"NO_VISUAL_MATCH word='{row.Word}' page={pageNum}");
                        }

                        foreach (var rect in rects)
                        {
                            if (rect == null || rect.GetWidth() <= 0 || rect.GetHeight() <= 0)
                                continue;

                            var quad = RectToQuadPoints(rect);

                            // -----------------------------------------
                            // 1️⃣ Highlight
                            // -----------------------------------------
                            try
                            {
                                var highlight = new PdfTextMarkupAnnotation(rect, PdfName.Highlight, quad);

                                if (row.Region.Equals("connector", StringComparison.OrdinalIgnoreCase))
                                    highlight.SetColor(new float[] { 1, 0, 0 });
                                else
                                    highlight.SetColor(new float[] { 1, 1, 0 });

                                page.AddAnnotation(highlight);
                            }
                            catch
                            {
                                // ignore bad highlight rect
                            }
                            // -----------------------------------------
                            // 2️⃣ Visible Word Label
                            // -----------------------------------------
                            try
                            {
                                // Autosize the label rectangle to the text.
                                float fontSize = 8f;
                                float lblOffset = 4f;

                                string labelText = row.Word.ToLowerInvariant();
                                var pdfFont = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
                                float textWidth = pdfFont.GetWidth(labelText, fontSize);
                                float paddingX = 4f; // left/right padding
                                float lblWidth = textWidth + paddingX * 2f;
                                float lblHeight = fontSize + 4f; // small vertical padding

                                var lblRect = new Rectangle(
                                    rect.GetLeft(),
                                    rect.GetTop() + lblOffset,
                                    lblWidth,
                                    lblHeight
                                );

                                var lblAnnotation = new PdfFreeTextAnnotation(
                                    lblRect,
                                    new PdfString(labelText)
                                );

                                // Font + size
                                lblAnnotation.SetDefaultAppearance(
                                    new PdfString("/Helv 8 Tf 0 0 0 rg")
                                );

                                // Use a light yellow background for labels (always)
                                var bgColor = new float[] { 1f, 1f, 0.6f };

                                // 1‑point border (last value)
                                lblAnnotation.SetBorder(new PdfArray(new float[] { 0, 0, 1 }));

                                // Create an explicit appearance stream that fills with the desired
                                // light yellow background and strokes a 1pt red border, then draws the text.
                                var appearance = new PdfFormXObject(new Rectangle(0, 0, lblWidth, lblHeight));
                                var canvas = new PdfCanvas(appearance, pdfDoc);

                                // Fill background (light yellow)
                                canvas.SaveState();
                                canvas.SetFillColor(new DeviceRgb(bgColor[0], bgColor[1], bgColor[2]));
                                canvas.Rectangle(0, 0, lblWidth, lblHeight);
                                canvas.Fill();

                                // Stroke border (red, 1pt)
                                canvas.SetLineWidth(1);
                                canvas.SetStrokeColor(new DeviceRgb(1f, 0f, 0f));
                                canvas.Rectangle(0.5f, 0.5f, lblWidth - 1f, lblHeight - 1f);
                                canvas.Stroke();

                                // Draw text centered horizontally and vertically using font metrics
                                canvas.BeginText();
                                canvas.SetFontAndSize(pdfFont, fontSize);
                                canvas.SetFillColor(ColorConstants.BLACK);

                                // horizontal center
                                float textX = (lblWidth - textWidth) / 2f;

                                // vertical center using ascent/descent to compute text height
                                float ascent = pdfFont.GetAscent(labelText, fontSize);
                                float descent = pdfFont.GetDescent(labelText, fontSize);
                                float textHeight = ascent - descent;
                                float textY = (lblHeight - textHeight) / 2f - descent;

                                canvas.MoveText(textX, textY);
                                canvas.ShowText(labelText);
                                canvas.EndText();

                                canvas.RestoreState();
                                canvas.Release();

                                // Attach the form XObject as the normal appearance (/AP /N)
                                var ap = new PdfDictionary();
                                ap.Put(PdfName.N, appearance.GetPdfObject());
                                lblAnnotation.GetPdfObject().Put(PdfName.AP, ap);
                                page.AddAnnotation(lblAnnotation);
                            }
                            catch
                            {
                                // ignore label failures
                            }
                        }
                        // Leaving the using block will close+flush correctly if no fatal exception happened.
                    }
                }
            }   
            catch
            {
                // If anything fatal happens, do NOT leave tmp around
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw; // <-- IMPORTANT: let caller see the real exception
            }

            // Success path: tmp must be a real PDF (non-trivial size)
            var fi = new FileInfo(tmpPath);
            if (!fi.Exists || fi.Length < 1024)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw new IOException($"Evidence PDF generation failed (temp output too small): {tmpPath} ({fi.Length} bytes)");
            }

            // Replace final atomically
            if (File.Exists(outputPdfPath))
                File.Delete(outputPdfPath);

            File.Move(tmpPath, outputPdfPath);
        }

        private static float[] RectToQuadPoints(Rectangle r)
        {
            float left = r.GetLeft();
            float right = r.GetRight();
            float top = r.GetTop();
            float bottom = r.GetBottom();

            return new float[]
            {
                left,  top,
                right, top,
                left,  bottom,
                right, bottom
            };
        }

        // --- keep your existing implementations below ---
        private static bool IsWordChar(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            char c = s[0];
            return char.IsLetterOrDigit(c) || c == '_';
        }

        private static List<Rectangle> FindLiteralChunkRects(PdfPage page, string needle)
        {
            var listener = new GlyphListener();
            var processor = new PdfCanvasProcessor(listener);
            processor.ProcessPageContent(page);

            var rects = new List<Rectangle>();

            if (string.IsNullOrWhiteSpace(needle))
                return rects;

            string target = needle.ToUpperInvariant();

            var glyphs = listener.Glyphs;

            int i = 0;

            while (i < glyphs.Count)
            {
                var rectsForWord = new List<Rectangle>();
                var wordBuilder = new System.Text.StringBuilder();

                // build a word from consecutive glyphs
                while (i < glyphs.Count &&
                       (char.IsLetterOrDigit(glyphs[i].Text[0]) || glyphs[i].Text[0] == '-'))
                {
                    wordBuilder.Append(glyphs[i].Text);
                    rectsForWord.Add(glyphs[i].Rect);
                    i++;
                }

                var word = wordBuilder.ToString().ToUpperInvariant();

                if (rectsForWord.Count > 0 && word.Contains(target))
                {
                    rects.Add(MergeRectangles(rectsForWord));
                }

                i++;
            }

            return rects;
        }

        private static Rectangle MergeRectangles(List<Rectangle> rects)
        {
            float left = rects.Min(r => r.GetLeft());
            float right = rects.Max(r => r.GetRight());
            float top = rects.Max(r => r.GetTop());
            float bottom = rects.Min(r => r.GetBottom());

            return new Rectangle(left, bottom, right - left, top - bottom);
        }

        private sealed class GlyphListener : IEventListener
        {
            public List<(string Text, Rectangle Rect)> Glyphs { get; } = new();

            public void EventOccurred(IEventData data, EventType type)
            {
                if (type != EventType.RENDER_TEXT)
                    return;

                var info = (TextRenderInfo)data;

                foreach (var chr in info.GetCharacterRenderInfos())
                {
                    string text = chr.GetText();
                    if (string.IsNullOrEmpty(text))
                        continue;

                    var ascent = chr.GetAscentLine().GetBoundingRectangle();
                    var descent = chr.GetDescentLine().GetBoundingRectangle();

                    float left = Math.Min(ascent.GetLeft(), descent.GetLeft());
                    float right = Math.Max(ascent.GetRight(), descent.GetRight());
                    float top = Math.Max(ascent.GetTop(), descent.GetTop());
                    float bottom = Math.Min(ascent.GetBottom(), descent.GetBottom());

                    var rect = new Rectangle(left, bottom, right - left, top - bottom);

                    Glyphs.Add((text, rect));
                }
            }

            public ICollection<EventType> GetSupportedEvents() =>
                new HashSet<EventType> { EventType.RENDER_TEXT };
        }
    }
}