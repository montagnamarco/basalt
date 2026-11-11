# Windows Word Processor

VB.NET WinForms word processor whose native project was generated in the Windows 11 Parallels VM using the installed .NET WinForms template. It was compiled through both the .NET SDK and Visual Studio `devenv`, then transferred to macOS and compiled in Basalt. Creation through the Visual Studio wizard and building in Basalt on Windows were not verified because VM UI automation was unavailable.

Both windows use standard WinForms `.vb`, `.Designer.vb` and `.resx` companions. Select `DocumentForm.vb` or `SearchForm.vb` in Basalt Solution Explorer to open the visual designer; expand the node to see its companion files. Layout, controls and menus live in `InitializeComponent`; application logic and event handlers stay in the handwritten partial class. Both forms have parameterless constructors for design tools.

Each document has an independent window. Menus provide New/Open/Save/Save As, Undo, clipboard commands, Find, bold, italic and word wrap. The status bar counts words. Closing or replacing a changed document prompts to save; TXT saves warn that formatting will be lost. Supported files are UTF-8 `.txt` and `.rtf`; DOCX is not supported.

Open `WindowsWordProcessor.sln` in Basalt on macOS or Visual Studio on Windows. Keep `net10.0-windows` and `UseWindowsForms`; Basalt supplies compatibility during the Mac build. On Windows, use `dotnet run --project WindowsWordProcessor.vbproj`.

Run `dotnet run --project WindowsWordProcessor.vbproj -- --self-test editor-results.txt` on Windows. Three control-level checks cover Unicode TXT persistence, two real independent windows and their close lifecycle, and bold RTF persistence through the formatting method. A failure returns a nonzero exit code. Dialog clicks, clipboard behavior and pixel rendering are not certified by these checks.
