# Basalt Calculator

VB.NET WinForms calculator created with the Basalt New Solution wizard. It includes decimal arithmetic, left-to-right chaining, square root, square, reciprocal, sign, memory and recallable history. It is a desktop sample, not an algebraic expression evaluator.

Open `BasaltCalculator.sln` in Basalt on macOS, or in Visual Studio on Windows. The project keeps its native `net10.0-windows` target; Basalt supplies its cross-platform WinForms runtime during the Mac build. Basalt needs its runtime sources or packaged WindowsDesktop support.

On Windows, `dotnet run --project BasaltCalculator.vbproj` starts the app. To run control-level checks, use `dotnet run --project BasaltCalculator.vbproj -- --self-test calculator-results.txt`. The seven groups cover chaining, memory, unary-operation chaining, memory-recall chaining, square-root chaining, division by zero and unary operations. A failing group returns a nonzero exit code. These checks invoke commands and inspect real controls; they do not certify button clicks or pixel rendering.
