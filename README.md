# SpotSearch

Fast search for Windows. Press **Alt + Space** anywhere, type, press **Enter**.

SpotSearch finds apps, Windows settings, files and folders on every drive, and the words inside your documents. It works offline and never uploads anything.

![Searching files](docs/search.png)

## Download

Get **SpotSearch-Setup.exe** from the [latest release](../../releases/latest) and run it.

- No administrator rights needed. It installs for your account only, in `%LocalAppData%\Programs\SpotSearch`.
- Uninstall from Settings > Apps > Installed apps. This also removes its index and settings.
- Windows 10 or 11, 64-bit.

Windows may show "Windows protected your PC" (SmartScreen) because the program is new and not code-signed. Click **More info** > **Run anyway**.

## What it searches

- **Apps and Windows settings**: `notepad`, `bluetooth`, `dark mode`
- **Files and folders** on all drives, including USB drives and SD cards while plugged in
- **Words inside files**: PDF, Word, Excel, PowerPoint, OpenDocument, EPUB, text and code files, old .doc/.xls/.ppt, .rtf, Outlook .msg
- **Text in pictures and scanned PDFs** with Windows' built-in OCR (turn it on in Folders & Settings)
- **Phone files** that Windows shows through Phone Link, listed after the same things on your PC (can be turned off)
- **Calculator**: `12*18%`, `200+10%`, `sqrt(144)+2^3`
- **Web search** as the last result (Google, Bing or DuckDuckGo)

![Calculator](docs/calculator.png)

## Search tips

| Type | To get |
|---|---|
| `type:pdf invoice` | only PDFs |
| `ext:xlsx budget` | only .xlsx files |
| `in:Documents tax` | only inside folders named Documents |
| `type:app` `type:folder` `type:image` `type:video` `type:code` | one kind of result |

Small typos are forgiven, and things you open often rank higher. **Pin to top** (in the details panel or on right-click) keeps a result first whenever it matches.

## Keys

| Key | Action |
|---|---|
| Alt + Space | open SpotSearch (other shortcuts in Settings) |
| Enter | open (files: show in folder) |
| Ctrl + Enter | open the file itself |
| Up / Down | move through results |
| Right-click | pin to top, copy path, run as administrator, properties |
| Esc | close |

## Privacy

Everything stays on your computer. The index is stored in `%LocalAppData%\SpotSearch`, together with a small log file (`spotsearch.log`) of starts and errors. SpotSearch makes no network connections of its own; web search only opens your browser when you choose it.

## Building from source

Needs Windows 10/11 with .NET Framework 4.8 (built in) and, for the installer, [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```powershell
.\get-libs.ps1          # downloads PdfPig and its dependencies from nuget.org into .\lib
.\build.ps1 -AppOnly    # builds build\app\SpotSearch.exe
.\build.ps1             # also builds dist\SpotSearch-Setup.exe
```

The app is C# and WPF, compiled with the `csc.exe` that ships with Windows, so no Visual Studio is needed.

## Credits

- [PdfPig](https://github.com/UglyToad/PdfPig) (Apache-2.0) reads text from PDFs.
- Microsoft .NET libraries System.Memory, System.Buffers, System.Numerics.Vectors, System.Runtime.CompilerServices.Unsafe and Microsoft.Bcl.HashCode (MIT).

## License

MIT. See [LICENSE](LICENSE).
