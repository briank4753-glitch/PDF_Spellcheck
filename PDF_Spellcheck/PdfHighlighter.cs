using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Annot;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Rectangle = iText.Kernel.Geom.Rectangle;

namespace PDF_Spellcheck
{
    public static class PdfHighlighter
    {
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
                        var rects = FindLiteralChunkRects(page, row.Word);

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
                                float lblHeight = 10f;
                                float lblOffset = 2f;

                                var lblRect = new Rectangle(
                                    rect.GetLeft(),
                                    rect.GetTop() + lblOffset,
                                    rect.GetWidth(),
                                    lblHeight
                                );

                                var lblAnnotation = new PdfFreeTextAnnotation(lblRect, new PdfString(row.Word));

                                // Font + size
                                lblAnnotation.SetDefaultAppearance(
                                    new PdfString("/Helv 8 Tf 0 0 0 rg")
                                );

                                // 🔳 Add background color (light yellow)
                                if (row.Region.Equals("connector", StringComparison.OrdinalIgnoreCase))
                                {
                                    lblAnnotation.SetColor(new float[] { 1f, 0.85f, 0.85f }); // light red
                                }
                                else
                                {
                                    lblAnnotation.SetColor(new float[] { 1f, 1f, 0.6f }); // light yellow
                                }

                                // Remove border
                                lblAnnotation.SetBorder(new PdfArray(new float[] { 0, 0, 0 }));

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

            for (int i = 0; i < glyphs.Count; i++)
            {
                int matchLength = 0;
                var matchedRects = new List<Rectangle>();

                while (i + matchLength < glyphs.Count &&
                       matchLength < target.Length &&
                       glyphs[i + matchLength].Text.ToUpperInvariant() == target[matchLength].ToString())
                {
                    matchedRects.Add(glyphs[i + matchLength].Rect);
                    matchLength++;
                }

                if (matchLength == target.Length)
                {
                    rects.Add(MergeRectangles(matchedRects));
                    i += matchLength - 1;
                }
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
                    if (string.IsNullOrWhiteSpace(text))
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