using System;
using System.Threading;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace SpotSearch
{
    /// <summary>
    /// Text recognition with the OCR engine built into Windows 10/11 (no downloads, works offline).
    /// Uses the OCR languages installed with your Windows display languages.
    /// </summary>
    public static class OcrHelper
    {
        private static readonly object EngineLock = new object();
        private static OcrEngine _engine;
        private static bool _initTried;

        public static bool IsAvailable
        {
            get { return GetEngine() != null; }
        }

        private static OcrEngine GetEngine()
        {
            lock (EngineLock)
            {
                if (!_initTried)
                {
                    _initTried = true;
                    try { _engine = OcrEngine.TryCreateFromUserProfileLanguages(); }
                    catch { _engine = null; }
                }
                return _engine;
            }
        }

        private static TResult Wait<TResult>(IAsyncOperation<TResult> op)
        {
            using (var ev = new ManualResetEventSlim(false))
            {
                op.Completed = (o, s) => ev.Set();
                if (op.Status == AsyncStatus.Started && !ev.Wait(60000))
                {
                    try { op.Cancel(); } catch { }
                    throw new TimeoutException("OCR timed out");
                }
                if (op.Status != AsyncStatus.Completed) throw new InvalidOperationException("OCR step failed: " + op.Status);
                return op.GetResults();
            }
        }

        /// <summary>Recognizes text in an encoded image (PNG, JPEG, BMP, GIF, TIFF). Returns "" on failure.</summary>
        public static string RecognizeImageBytes(byte[] bytes)
        {
            var engine = GetEngine();
            if (engine == null || bytes == null || bytes.Length < 64) return string.Empty;
            try
            {
                using (var ms = new InMemoryRandomAccessStream())
                {
                    var writer = new DataWriter(ms);
                    writer.WriteBytes(bytes);
                    Wait(writer.StoreAsync());
                    writer.DetachStream();
                    ms.Seek(0);

                    var decoder = Wait(BitmapDecoder.CreateAsync(ms));
                    uint w = decoder.PixelWidth, h = decoder.PixelHeight;
                    if (w < 24 || h < 24) return string.Empty;

                    var transform = new BitmapTransform();
                    uint max = OcrEngine.MaxImageDimension;
                    if (w > max || h > max)
                    {
                        double scale = Math.Min((double)max / w, (double)max / h);
                        transform.ScaledWidth = (uint)(w * scale);
                        transform.ScaledHeight = (uint)(h * scale);
                    }

                    var bitmap = Wait(decoder.GetSoftwareBitmapAsync(
                        BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                        ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage));
                    try
                    {
                        lock (EngineLock)
                        {
                            var result = Wait(engine.RecognizeAsync(bitmap));
                            return result.Text ?? string.Empty;
                        }
                    }
                    finally
                    {
                        bitmap.Dispose();
                    }
                }
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
