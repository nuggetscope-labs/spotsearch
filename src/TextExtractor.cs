using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace SpotSearch
{
    public sealed class ExtractOptions
    {
        public long MaxBytes;
        public bool OldOffice;
        public bool Ocr;
    }

    public static class TextExtractor
    {
        public const int MaxTextChars = 180000;

        // Code and data files keep only their first part: plenty to find them, and a big
        // .js/.json/.xml file no longer costs up to 360 KB of RAM each.
        public const int MaxCodeTextChars = 20000;

        private static readonly HashSet<string> CodeAndDataExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".json", ".xml", ".html", ".htm", ".py", ".ps1", ".psm1", ".bat", ".cmd", ".vbs", ".sh",
            ".js", ".ts", ".jsx", ".tsx", ".cs", ".java", ".cpp", ".c", ".h", ".go", ".rs", ".php", ".rb", ".kt", ".swift",
            ".css", ".scss", ".sql", ".ini", ".cfg", ".conf", ".yaml", ".yml", ".toml", ".log"
        };

        public static bool IsCodeOrData(string ext)
        {
            return !string.IsNullOrEmpty(ext) && CodeAndDataExts.Contains(ext);
        }

        /// <summary>True when stored text of this size might be over the cap for its type (older indexes).</summary>
        public static bool NeedsCap(int textBytes, string ext)
        {
            return textBytes > MaxCodeTextChars && IsCodeOrData(ext);
        }

        public static string CapForExtension(string text, string ext)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(ext)) return text ?? string.Empty;
            if (CodeAndDataExts.Contains(ext) && text.Length > MaxCodeTextChars) return text.Substring(0, MaxCodeTextChars);
            return text;
        }
        private const int MaxPdfTextPages = 150;
        private const int MaxPdfOcrPages = 15;

        private static readonly HashSet<string> PlainTextExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".md", ".csv", ".tsv", ".json", ".xml", ".html", ".htm",
            ".py", ".ps1", ".psm1", ".bat", ".cmd", ".vbs", ".sh",
            ".js", ".ts", ".jsx", ".tsx", ".cs", ".java", ".cpp", ".c", ".h", ".go", ".rs", ".php", ".rb", ".kt", ".swift",
            ".css", ".scss", ".sql", ".ini", ".cfg", ".conf", ".yaml", ".yml", ".toml", ".log", ".srt", ".vtt"
        };

        private static readonly HashSet<string> OfficeZipExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".docx", ".docm", ".xlsx", ".xlsm", ".pptx", ".pptm", ".odt", ".ods", ".odp", ".epub"
        };

        /// <summary>Formats read through the Windows IFilter text filters.</summary>
        private static readonly HashSet<string> IFilterExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".doc", ".dot", ".xls", ".xlt", ".ppt", ".pps", ".pot", ".rtf", ".msg", ".vsd"
        };

        public static readonly HashSet<string> OcrImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff"
        };

        // OneDrive / iCloud / Dropbox "online-only" placeholders. Opening one makes Windows download it,
        // so we never read their contents (names are still searchable).
        private const int AttrOffline = 0x1000, AttrRecallOnOpen = 0x40000, AttrRecallOnDataAccess = 0x400000;

        public static bool IsCloudOnly(FileAttributes attrs)
        {
            return ((int)attrs & (AttrOffline | AttrRecallOnOpen | AttrRecallOnDataAccess)) != 0;
        }

        public static bool IsCloudOnly(string path)
        {
            try { return IsCloudOnly(File.GetAttributes(path)); }
            catch { return false; }
        }

        public static bool IsContentSupported(string ext, AppConfig cfg)
        {
            if (string.IsNullOrEmpty(ext)) return false;
            if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || OfficeZipExts.Contains(ext) || PlainTextExts.Contains(ext))
                return true;
            if (cfg.IndexOldOfficeFiles && IFilterExts.Contains(ext)) return true;
            if (cfg.OcrImages && OcrImageExts.Contains(ext)) return true;
            return false;
        }

        public static ExtractOptions OptionsFrom(AppConfig cfg)
        {
            return new ExtractOptions
            {
                MaxBytes = (long)cfg.MaxContentFileSizeMB * 1024L * 1024L,
                OldOffice = cfg.IndexOldOfficeFiles,
                Ocr = cfg.OcrImages
            };
        }

        public static string Extract(string filePath, ExtractOptions opt)
        {
            try
            {
                var fi = new FileInfo(filePath);
                if (!fi.Exists || fi.Length == 0 || fi.Length > opt.MaxBytes) return string.Empty;
                if (IsCloudOnly(fi.Attributes)) return string.Empty;

                string ext = fi.Extension.ToLowerInvariant();
                if (ext == ".pdf") return ExtractPdf(filePath, opt.Ocr);
                if (ext == ".docx" || ext == ".docm") return ExtractZipXmlText(filePath, p => p.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase) || p.StartsWith("word/header", StringComparison.OrdinalIgnoreCase) || p.StartsWith("word/footer", StringComparison.OrdinalIgnoreCase) || p.Equals("word/footnotes.xml", StringComparison.OrdinalIgnoreCase));
                if (ext == ".xlsx" || ext == ".xlsm") return ExtractZipXmlText(filePath, p => p.Equals("xl/sharedStrings.xml", StringComparison.OrdinalIgnoreCase) || (p.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)));
                if (ext == ".pptx" || ext == ".pptm") return ExtractZipXmlText(filePath, p => (p.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) || p.StartsWith("ppt/notesSlides/", StringComparison.OrdinalIgnoreCase)) && p.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
                if (ext == ".odt" || ext == ".ods" || ext == ".odp") return ExtractZipXmlText(filePath, p => p.Equals("content.xml", StringComparison.OrdinalIgnoreCase));
                if (ext == ".epub") return ExtractEpub(filePath);
                if (PlainTextExts.Contains(ext)) return CapForExtension(ExtractPlainText(filePath), ext);
                if (opt.OldOffice && IFilterExts.Contains(ext))
                {
                    string viaFilter = NormalizeWhitespace(IFilterReader.ReadText(filePath, MaxTextChars));
                    if (viaFilter.Length > 0) return viaFilter;
                    // Many ".xls"/".doc" files are really HTML or XML (exported by web apps and scripts).
                    return ExtractMarkupOrText(filePath);
                }
                if (opt.Ocr && OcrImageExts.Contains(ext)) return NormalizeWhitespace(OcrHelper.RecognizeImageBytes(File.ReadAllBytes(filePath)));
            }
            catch { }
            return string.Empty;
        }

        private static string ExtractPdf(string path, bool ocr)
        {
            var sb = new StringBuilder();
            int ocrPagesDone = 0;
            using (var doc = PdfDocument.Open(path))
            {
                int pageCap = Math.Min(doc.NumberOfPages, MaxPdfTextPages);
                for (int i = 1; i <= pageCap; i++)
                {
                    Page page;
                    try { page = doc.GetPage(i); }
                    catch { continue; }

                    string text = null;
                    try { text = page.Text; } catch { }

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        sb.Append(text).Append(' ');
                    }
                    else if (ocr && ocrPagesDone < MaxPdfOcrPages)
                    {
                        // Scanned page: no text layer, so read the page's pictures with OCR.
                        ocrPagesDone++;
                        try
                        {
                            foreach (var img in page.GetImages())
                            {
                                byte[] bytes;
                                if (!img.TryGetPng(out bytes))
                                    bytes = img.RawMemory.ToArray(); // JPEG pages decode directly
                                string t = OcrHelper.RecognizeImageBytes(bytes);
                                if (!string.IsNullOrWhiteSpace(t)) sb.Append(t).Append(' ');
                            }
                        }
                        catch { }
                    }
                    if (sb.Length >= MaxTextChars) break;
                }
            }
            return NormalizeWhitespace(sb.ToString());
        }

        private static string ExtractZipXmlText(string path, Func<string, bool> entryFilter)
        {
            var sb = new StringBuilder();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries)
                {
                    if (!entryFilter(entry.FullName)) continue;
                    using (var es = entry.Open())
                    using (var xr = XmlReader.Create(es, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreWhitespace = true, XmlResolver = null }))
                    {
                        while (xr.Read())
                        {
                            if (xr.NodeType == XmlNodeType.Text || xr.NodeType == XmlNodeType.CDATA)
                            {
                                string v = xr.Value;
                                if (!string.IsNullOrWhiteSpace(v))
                                {
                                    sb.Append(v).Append(' ');
                                    if (sb.Length >= MaxTextChars) break;
                                }
                            }
                        }
                    }
                    if (sb.Length >= MaxTextChars) break;
                }
            }
            return NormalizeWhitespace(sb.ToString());
        }

        private static string ExtractEpub(string path)
        {
            var sb = new StringBuilder();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries)
                {
                    if (!(entry.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                       || entry.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase)
                       || entry.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)))
                        continue;

                    using (var es = entry.Open())
                    using (var sr = new StreamReader(es, Encoding.UTF8, true))
                    {
                        string raw = sr.ReadToEnd();
                        string clean = Regex.Replace(raw, "<[^>]+>", " ");
                        sb.Append(System.Net.WebUtility.HtmlDecode(clean)).Append(' ');
                        if (sb.Length >= MaxTextChars) break;
                    }
                }
            }
            return NormalizeWhitespace(sb.ToString());
        }

        private static string ExtractPlainText(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs, Encoding.UTF8, true))
            {
                char[] buf = new char[MaxTextChars];
                int read = sr.ReadBlock(buf, 0, buf.Length);
                if (read <= 0) return string.Empty;
                // Skip binary files that only have a text-like extension.
                int nul = 0;
                for (int i = 0; i < Math.Min(read, 4000); i++) if (buf[i] == '\0') nul++;
                if (nul > 10) return string.Empty;
                return NormalizeWhitespace(new string(buf, 0, read));
            }
        }

        private static string ExtractMarkupOrText(string path)
        {
            string text = ExtractPlainText(path);
            if (text.Length == 0) return string.Empty;
            if (text[0] != '<') return string.Empty; // binary or unknown: leave it
            string clean = Regex.Replace(text, "<[^>]+>", " ");
            return NormalizeWhitespace(System.Net.WebUtility.HtmlDecode(clean));
        }

        public static string NormalizeWhitespace(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            string collapsed = Regex.Replace(s, @"\s+", " ").Trim();
            return collapsed.Length > MaxTextChars ? collapsed.Substring(0, MaxTextChars) : collapsed;
        }
    }
}
