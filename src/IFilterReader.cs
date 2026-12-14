using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SpotSearch
{
    /// <summary>
    /// Reads text through the Windows IFilter interface — the same text filters Windows Search uses.
    /// Windows ships filters for old Office files (.doc, .xls, .ppt), .rtf, .msg and more.
    /// </summary>
    internal static class IFilterReader
    {
        private const int S_OK = 0;
        private const int FILTER_E_END_OF_CHUNKS = unchecked((int)0x80041700);
        private const int FILTER_E_NO_MORE_TEXT = unchecked((int)0x80041701);
        private const int FILTER_S_LAST_TEXT = 0x00041709;
        private const int CHUNK_TEXT = 0x1;

        [Flags]
        private enum IFILTER_INIT : uint
        {
            CANON_PARAGRAPHS = 1,
            HARD_LINE_BREAKS = 2,
            CANON_HYPHENS = 4,
            CANON_SPACES = 8,
            APPLY_INDEX_ATTRIBUTES = 16
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPSPEC
        {
            public uint ulKind;
            public IntPtr data; // union { PROPID; LPWSTR }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FULLPROPSPEC
        {
            public Guid guidPropSet;
            public PROPSPEC psProperty;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STAT_CHUNK
        {
            public uint idChunk;
            public int breakType;
            public int flags;
            public uint locale;
            public FULLPROPSPEC attribute;
            public uint idChunkSource;
            public uint cwcStartSource;
            public uint cwcLenSource;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FILTERREGION
        {
            public uint idChunk;
            public uint cwcStart;
            public uint cwcExtent;
        }

        [ComImport]
        [Guid("89BCB740-6119-101A-BCB7-00DD010655AF")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFilter
        {
            [PreserveSig]
            int Init(IFILTER_INIT grfFlags, uint cAttributes, IntPtr aAttributes, out uint pdwFlags);

            [PreserveSig]
            int GetChunk(out STAT_CHUNK pStat);

            [PreserveSig]
            int GetText(ref uint pcwcBuffer, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] char[] awcBuffer);

            [PreserveSig]
            int GetValue(ref IntPtr ppPropValue);

            [PreserveSig]
            int BindRegion(ref FILTERREGION origPos, ref Guid riid, ref IntPtr ppunk);
        }

        [DllImport("query.dll", CharSet = CharSet.Unicode)]
        private static extern int LoadIFilter(string pwcsPath, IntPtr pUnkOuter, out IntPtr ppIUnk);

        public static string ReadText(string path, int maxChars)
        {
            IntPtr unk = IntPtr.Zero;
            IFilter filter = null;
            var sb = new StringBuilder();
            try
            {
                if (LoadIFilter(path, IntPtr.Zero, out unk) != S_OK || unk == IntPtr.Zero) return string.Empty;
                filter = (IFilter)Marshal.GetObjectForIUnknown(unk);

                uint flags;
                var init = IFILTER_INIT.CANON_PARAGRAPHS | IFILTER_INIT.HARD_LINE_BREAKS | IFILTER_INIT.CANON_HYPHENS
                         | IFILTER_INIT.CANON_SPACES | IFILTER_INIT.APPLY_INDEX_ATTRIBUTES;
                if (filter.Init(init, 0, IntPtr.Zero, out flags) != S_OK) return string.Empty;

                var buffer = new char[8192];
                int safety = 0;
                while (sb.Length < maxChars && safety++ < 100000)
                {
                    STAT_CHUNK chunk;
                    int hr = filter.GetChunk(out chunk);
                    if (hr == FILTER_E_END_OF_CHUNKS || hr < 0) break;
                    if ((chunk.flags & CHUNK_TEXT) == 0) continue;

                    while (sb.Length < maxChars)
                    {
                        uint len = (uint)buffer.Length;
                        int thr = filter.GetText(ref len, buffer);
                        if (thr == FILTER_E_NO_MORE_TEXT || thr < 0) break;
                        if (len > 0) sb.Append(buffer, 0, (int)Math.Min(len, (uint)buffer.Length)).Append(' ');
                        if (thr == FILTER_S_LAST_TEXT) break;
                    }
                }
            }
            catch
            {
                // Missing or broken filter: no content for this file.
            }
            finally
            {
                if (filter != null) { try { Marshal.ReleaseComObject(filter); } catch { } }
                if (unk != IntPtr.Zero) { try { Marshal.Release(unk); } catch { } }
            }
            return sb.ToString();
        }
    }
}
