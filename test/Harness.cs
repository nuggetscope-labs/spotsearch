using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using SpotSearch;

// Headless checks of the SpotSearch engine (not shipped). Usage: Harness.exe <testDir> [bigRoot]
class Harness
{
    static int fails = 0;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what); if (!ok) fails++; }

    static List<SearchResult> S(SearchIndex idx, string q, string filter = "All")
    {
        return idx.Search(q, filter, 80, CancellationToken.None);
    }
    static bool Has(List<SearchResult> r, string nameContains)
    {
        return r.Any(x => x.Item.Name.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) >= 0);
    }
    static void WaitIdle(SearchIndex idx, int maxSec)
    {
        var sw = Stopwatch.StartNew();
        Thread.Sleep(500);
        while ((idx.IsIndexing || idx.PendingContentCount > 0) && sw.Elapsed.TotalSeconds < maxSec) Thread.Sleep(200);
    }

    static int Main(string[] args)
    {
        string dir = args[0];
        string srcAssets = args.Length > 2 ? args[2] : null;

        // ---------- fixture
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(Path.Combine(dir, "Projects", "Alpha"));
        Directory.CreateDirectory(Path.Combine(dir, "Projects", "Beta", "Deep"));
        Directory.CreateDirectory(Path.Combine(dir, ".hiddencache"));
        File.WriteAllText(Path.Combine(dir, "Projects", "Alpha", "notes.txt"), "The quarterly zebrafinance report mentions unicornrevenue.");
        File.WriteAllText(Path.Combine(dir, "Projects", "Beta", "Deep", "invoice_march.csv"), "id,amount\n1,500 crocodilepay");
        File.WriteAllText(Path.Combine(dir, ".hiddencache", "secret.txt"), "shouldnotappear");
        File.WriteAllText(Path.Combine(dir, "Projects", "letter.rtf"), @"{\rtf1\ansi\deff0 {\fonttbl {\f0 Arial;}} \f0 Dear {\b koalabold} customer, thanks.\par}");
        if (srcAssets != null)
        {
            foreach (var f in new[] { "Trading_Bot_v71_Guide.pdf", "holiday_page_6.png", "New_Rules_40Day_Backtest.xls", "Holiday_Budget_Event_Guide.epub" })
            {
                string p = Path.Combine(srcAssets, f);
                if (File.Exists(p)) File.Copy(p, Path.Combine(dir, "Projects", f));
            }
        }

        var cfg = new AppConfig
        {
            ConfigVersion = 2,
            IncludeAllDrives = false,
            IncludeRemovableDrives = false,
            SearchRoots = new List<string> { dir },
            OcrImages = true,
            IndexOldOfficeFiles = true,
            DownloadsFolder = dir,
            DocumentsDocsFolder = Path.Combine(dir, "DocsOut")
        };

        var usage = new UsageTracker();
        var idx = new SearchIndex(usage);
        idx.StatusChanged += m => { };
        var sw = Stopwatch.StartNew();
        idx.Initialize(cfg);
        WaitIdle(idx, 180);
        Console.WriteLine("Indexed fixture: " + idx.Count + " items in " + sw.ElapsedMilliseconds + " ms");
        Thread.Sleep(4000); // apps load in background

        // ---------- names, content, filters
        Check(Has(S(idx, "notes"), "notes.txt"), "file name search");
        Check(Has(S(idx, "zebrafinance"), "notes.txt"), "text inside .txt");
        Check(Has(S(idx, "crocodilepay"), "invoice_march"), "text inside .csv in nested folder");
        Check(Has(S(idx, "invoice type:csv"), "invoice_march"), "type: filter");
        Check(Has(S(idx, "invoice in:Deep"), "invoice_march"), "in: filter");
        Check(!Has(S(idx, "shouldnotappear"), "secret"), "dot/hidden folders skipped");
        Check(Has(S(idx, "unicornrevenue", "ContentOnly"), "notes.txt"), "Inside Text filter");
        Check(Has(S(idx, "invioce"), "invoice_march"), "typo tolerance (invioce -> invoice)");
        Check(Has(S(idx, "koalabold"), "letter.rtf"), "RTF text via Windows IFilter");

        if (srcAssets != null)
        {
            var pdf = S(idx, "Trading_Bot_v71");
            Check(Has(pdf, "Trading_Bot_v71_Guide.pdf"), "PDF by name");
            var pdfItem = pdf.FirstOrDefault(r => r.Item.Name.EndsWith(".pdf"));
            Check(pdfItem != null && (pdfItem.Item.Content ?? "").Length > 100, "PDF text extracted (" + (pdfItem == null ? 0 : (pdfItem.Item.Content ?? "").Length) + " chars)");
            var png = S(idx, "holiday_page_6").FirstOrDefault();
            string ocr = png == null ? "" : (png.Item.Content ?? "");
            Check(ocr.IndexOf("gift", StringComparison.OrdinalIgnoreCase) >= 0, "OCR text from image (" + ocr.Length + " chars)");
            Check(Has(S(idx, "Cut out these 8"), "holiday_page_6"), "search finds OCR'd words");
            var xls = S(idx, "New_Rules_40Day").FirstOrDefault();
            Check(xls != null && (xls.Item.Content ?? "").Length > 50, "XML-based .xls read via fallback (" + (xls == null ? -1 : (xls.Item.Content ?? "").Length) + " chars)");
            var epub = S(idx, "Holiday_Budget_Event_Guide").FirstOrDefault();
            Check(epub != null && (epub.Item.Content ?? "").Length > 100, "EPUB text extracted");
        }

        // ---------- calculator, web, apps, settings
        var calc = S(idx, "12*18+2^3");
        Check(calc.Count > 0 && calc[0].Item.Kind == ItemKind.Calculator && calc[0].Item.LaunchTarget == "224", "calculator 12*18+2^3 = 224 (" + (calc.Count > 0 ? calc[0].Item.Name : "-") + ")");
        Check(S(idx, "sqrt(144)")[0].Item.LaunchTarget == "12", "calculator sqrt(144) = 12");
        Check(S(idx, "12*18%+5")[0].Item.LaunchTarget == "7.16", "calculator 12*18%+5 = 7.16 (" + S(idx, "12*18%+5")[0].Item.LaunchTarget + ")");
        Check(S(idx, "200+10%")[0].Item.LaunchTarget == "220", "calculator 200+10% = 220");
        Check(S(idx, "17 % 5")[0].Item.LaunchTarget == "2", "calculator 17 % 5 = 2 (remainder)");
        Check(!S(idx, "trading-bot").Any(r => r.Item.Kind == ItemKind.Calculator), "no calculator for normal text with dash");
        Check(S(idx, "zebra").Last().Item.Kind == ItemKind.WebSearch, "web search result at end");
        var np = S(idx, "notepad");
        Check(np.Any(r => r.Item.Kind == ItemKind.App), "installed app found (notepad)");
        Check(np.Count > 0 && np[0].Item.Kind == ItemKind.App, "apps rank first");
        Check(S(idx, "bluetooth").Any(r => r.Item.Kind == ItemKind.Setting), "Windows setting found (bluetooth)");
        Check(S(idx, "dark mode").Any(r => r.Item.Kind == ItemKind.Setting), "setting by keyword (dark mode)");

        // ---------- live updates (watcher)
        string newFile = Path.Combine(dir, "Projects", "Alpha", "fresh_platypus.txt");
        File.WriteAllText(newFile, "kangaroojump");
        Thread.Sleep(4500); WaitIdle(idx, 30);
        Check(Has(S(idx, "fresh_platypus"), "fresh_platypus"), "new file appears automatically");
        Check(Has(S(idx, "kangaroojump"), "fresh_platypus"), "new file's text is searchable");

        string beta = Path.Combine(dir, "Projects", "Beta");
        string gamma = Path.Combine(dir, "Projects", "Gamma");
        Directory.Move(beta, gamma);
        Thread.Sleep(4500); WaitIdle(idx, 30);
        var afterRename = S(idx, "invoice_march");
        Check(afterRename.Any(r => r.Item.FullPath.IndexOf("\\Gamma\\", StringComparison.OrdinalIgnoreCase) >= 0), "renamed folder: files found at new path");
        Check(!afterRename.Any(r => r.Item.FullPath.IndexOf("\\Beta\\", StringComparison.OrdinalIgnoreCase) >= 0), "renamed folder: no stale old paths");

        Directory.Delete(gamma, true);
        Thread.Sleep(3000);
        var stale = S(idx, "invoice_march").Where(r => !r.Item.IsVirtual && r.Item.Name.IndexOf("invoice_march", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        foreach (var r in stale) Console.WriteLine("      still listed: " + r.Item.FullPath + " exists=" + File.Exists(r.Item.FullPath) + " dir=" + r.Item.DirectoryPath);
        Check(stale.Count == 0, "deleted folder: children removed");

        string moved = Path.Combine(Path.GetTempPath(), "ss_movein_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(moved, "inner"));
        File.WriteAllText(Path.Combine(moved, "inner", "movedin_wombat.txt"), "x");
        string movedDest = Path.Combine(dir, "Projects", "MovedIn");
        if (Path.GetPathRoot(moved) == Path.GetPathRoot(dir)) Directory.Move(moved, movedDest);
        else { Directory.CreateDirectory(Path.Combine(movedDest, "inner")); File.Copy(Path.Combine(moved, "inner", "movedin_wombat.txt"), Path.Combine(movedDest, "inner", "movedin_wombat.txt")); }
        Thread.Sleep(4500); WaitIdle(idx, 30);
        Check(Has(S(idx, "movedin_wombat"), "movedin_wombat"), "folder moved in: its contents are indexed");

        // ---------- organizer: locked file is skipped, rest continue; undo restores
        string dl = Path.Combine(dir, "DL");
        Directory.CreateDirectory(dl);
        File.WriteAllText(Path.Combine(dl, "a.pdf"), "pdf");
        File.WriteAllText(Path.Combine(dl, "b.jpg"), "jpg");
        File.WriteAllText(Path.Combine(dl, "c.zip"), "zip");
        using (var locked = new FileStream(Path.Combine(dl, "locked.mp4"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var res = OrganizerService.RunSort(dl, Path.Combine(dir, "DocsOut"), 0, true);
            Check(res.Count(r => r.Error == null) == 3, "organizer moved 3 files despite a locked one");
            Check(res.Any(r => r.Error != null && r.SourcePath.EndsWith("locked.mp4")), "locked file reported as skipped");
        }
        var undo = OrganizerService.UndoLastSort();
        Check(undo.Restored == 3 && File.Exists(Path.Combine(dl, "a.pdf")) && File.Exists(Path.Combine(dl, "b.jpg")), "undo restored all 3 files");

        idx.Dispose();

        // ---------- optional: speed on a real drive
        if (args.Length > 1 && args[1] != "-")
        {
            var big = new AppConfig { ConfigVersion = 2, IncludeAllDrives = false, SearchRoots = new List<string> { args[1] }, IndexContent = false };
            var idx2 = new SearchIndex(null);
            var sw2 = Stopwatch.StartNew();
            idx2.Initialize(big);
            WaitIdle(idx2, 900);
            Console.WriteLine(string.Format("SPEED  full scan of {0}: {1:N0} items in {2:N1} s", args[1], idx2.Count, sw2.Elapsed.TotalSeconds));
            foreach (var q in new[] { "report", "invoice pdf", "setup.exe", "zz_no_such_file_qq" })
            {
                var t = Stopwatch.StartNew();
                var r = idx2.Search(q, "All", 80, CancellationToken.None);
                Console.WriteLine(string.Format("SPEED  search '{0}': {1} results in {2} ms", q, r.Count, t.ElapsedMilliseconds));
            }
            idx2.Dispose();
        }

        Console.WriteLine(fails == 0 ? "ALL CHECKS PASSED" : (fails + " CHECK(S) FAILED"));
        return fails;
    }
}
