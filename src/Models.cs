using System;
using System.Collections.Generic;
using System.Text;

namespace SpotSearch
{
    public enum ItemKind
    {
        Folder = 0,
        Pdf = 1,
        Document = 2,
        Spreadsheet = 3,
        Image = 4,
        Video = 5,
        Audio = 6,
        Program = 7,
        Archive = 8,
        Code = 9,
        Other = 10,
        App = 11,
        Setting = 12,
        Calculator = 13,
        WebSearch = 14
    }

    public sealed class IndexedItem
    {
        public string FullPath { get; set; }
        public string Name { get; set; }
        public string DirectoryPath { get; set; }
        public string Extension { get; set; }
        public bool IsFolder { get; set; }
        public ItemKind Kind { get; set; }
        public long SizeBytes { get; set; }
        public long LastWriteTicks { get; set; }
        public bool ContentIndexed { get; set; }

        // The words read from inside the file, kept as UTF-8: one byte per letter for most text instead
        // of two, which roughly halves the memory the index uses. Searched in place (see FindText).
        private byte[] _text;

        /// <summary>The text inside the file. Reading it decodes a copy, so search code uses FindText instead.</summary>
        public string Content
        {
            get { var t = _text; return t == null || t.Length == 0 ? string.Empty : Encoding.UTF8.GetString(t); }
            set { _text = string.IsNullOrEmpty(value) ? null : Encoding.UTF8.GetBytes(value); }
        }

        public bool HasText { get { var t = _text; return t != null && t.Length > 0; } }

        /// <summary>Size of the stored text in bytes.</summary>
        public int TextBytes { get { var t = _text; return t == null ? 0 : t.Length; } }

        /// <summary>Shares another item's text (the bytes are never changed, only replaced).</summary>
        public void ShareTextFrom(IndexedItem other) { _text = other == null ? null : other._text; }

        /// <summary>Byte position of the word in the text, ignoring case, or -1.</summary>
        public int FindText(TextToken token)
        {
            var t = _text;
            if (t == null || t.Length == 0) return -1;
            if (token.Ascii != null) return IndexOfAsciiIgnoreCase(t, token.Ascii);
            // Word with letters outside A-Z (é, ü, Hindi...): decode and use the normal comparison.
            string s = Encoding.UTF8.GetString(t);
            int ci = s.IndexOf(token.Raw, StringComparison.OrdinalIgnoreCase);
            return ci < 0 ? -1 : Encoding.UTF8.GetByteCount(s.Substring(0, ci));
        }

        /// <summary>A short piece of text around a match, for the result list.</summary>
        public string TextSnippet(int byteIdx, int byteLen)
        {
            var t = _text;
            if (t == null || byteIdx < 0 || byteIdx >= t.Length) return string.Empty;
            int start = Math.Max(0, byteIdx - 45);
            while (start > 0 && (t[start] & 0xC0) == 0x80) start--;          // don't cut a letter in half
            int end = Math.Min(t.Length, byteIdx + byteLen + 110);
            while (end < t.Length && (t[end] & 0xC0) == 0x80) end++;
            string seg = Encoding.UTF8.GetString(t, start, end - start).Trim();
            if (start > 0) seg = "..." + seg;
            if (end < t.Length) seg = seg + "...";
            return seg;
        }

        // Plain A-Z case folding is exactly what OrdinalIgnoreCase does for an all-ASCII word,
        // and in UTF-8 no byte of another letter can look like an ASCII one.
        private static int IndexOfAsciiIgnoreCase(byte[] hay, byte[] needle)
        {
            int m = needle.Length;
            if (m == 0) return 0;
            int last = hay.Length - m;
            byte f = needle[0];
            byte fu = (f >= (byte)'a' && f <= (byte)'z') ? (byte)(f - 32) : f;
            for (int i = 0; i <= last; i++)
            {
                byte b = hay[i];
                if (b != f && b != fu) continue;
                int j = 1;
                for (; j < m; j++)
                {
                    byte c = hay[i + j];
                    if (c >= (byte)'A' && c <= (byte)'Z') c = (byte)(c + 32);
                    if (c != needle[j]) break;
                }
                if (j == m) return i;
            }
            return -1;
        }

        /// <summary>For apps, settings, calculator and web results: what to launch or copy.</summary>
        public string LaunchTarget { get; set; }

        public bool IsVirtual
        {
            get { return Kind == ItemKind.App || Kind == ItemKind.Setting || Kind == ItemKind.Calculator || Kind == ItemKind.WebSearch; }
        }
    }

    /// <summary>One search word, prepared once per search for FindText.</summary>
    public sealed class TextToken
    {
        public readonly string Raw;
        /// <summary>Lower-case ASCII bytes, or null when the word has other letters.</summary>
        public readonly byte[] Ascii;
        public readonly int ByteLength;

        public TextToken(string raw)
        {
            Raw = raw ?? string.Empty;
            bool ascii = true;
            foreach (char c in Raw) if (c > 127) { ascii = false; break; }
            if (ascii)
            {
                Ascii = new byte[Raw.Length];
                for (int i = 0; i < Raw.Length; i++) { char c = char.ToLowerInvariant(Raw[i]); Ascii[i] = (byte)c; }
            }
            ByteLength = Encoding.UTF8.GetByteCount(Raw);
        }
    }

    public sealed class SearchResult
    {
        public IndexedItem Item { get; set; }
        public int Score { get; set; }
        public string Snippet { get; set; }
        public bool MatchedInContent { get; set; }
    }

    public sealed class AppConfig
    {
        public int ConfigVersion { get; set; }

        /// <summary>Extra folders to search (in addition to all drives when IncludeAllDrives is on).</summary>
        public List<string> SearchRoots { get; set; }
        public bool IncludeAllDrives { get; set; }
        public bool IncludeRemovableDrives { get; set; }
        public List<string> ExcludedFolders { get; set; }

        public string HotkeyMode { get; set; }
        public bool IndexContent { get; set; }
        public bool IndexOldOfficeFiles { get; set; }
        public bool OcrImages { get; set; }
        public bool IncludeHiddenAndSystem { get; set; }
        /// <summary>Phone files that Windows mirrors through Phone Link (the CrossDevice folder).</summary>
        public bool IncludePhoneFiles { get; set; }
        public bool StartWithWindows { get; set; }
        public int MaxContentFileSizeMB { get; set; }
        public string WebSearchUrl { get; set; }

        public string DownloadsFolder { get; set; }
        public string DocumentsDocsFolder { get; set; }
        public int AutoSortMinAgeDays { get; set; }

        public AppConfig()
        {
            ConfigVersion = 0;
            SearchRoots = new List<string>();
            IncludeAllDrives = true;
            IncludeRemovableDrives = true;
            ExcludedFolders = new List<string>();
            HotkeyMode = "AltSpace";
            IndexContent = true;
            IndexOldOfficeFiles = true;
            OcrImages = false;
            IncludeHiddenAndSystem = false;
            IncludePhoneFiles = true;
            StartWithWindows = true;
            MaxContentFileSizeMB = 50;
            WebSearchUrl = "https://www.google.com/search?q={0}";
            DownloadsFolder = string.Empty;
            DocumentsDocsFolder = string.Empty;
            AutoSortMinAgeDays = 7;
        }
    }
}
