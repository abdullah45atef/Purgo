# Contributing to Purgo

Thank you for your interest in contributing to **Purgo**!

## Development Setup

1. Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows.
2. Clone the repository:
   ```powershell
   git clone https://github.com/abdullah45atef/Purgo.git
   cd Purgo
   ```
3. Build without triggering UAC elevation during development:
   ```powershell
   dotnet build Purgo -p:NoElevate=true
   ```
4. Run locally:
   ```powershell
   dotnet run --project Purgo -p:NoElevate=true
   ```

## Guidelines

- Keep changes focused, clean, and consistent with the existing MVVM structure (`Core`, `Models`, `Native`, `Services`, `ViewModels`, `Views`).
- Any new user-facing UI string should use `L.T(...)` / `{l:T '...'}` and include an Arabic translation in `Purgo/Core/Arabic.cs`.
- Never bypass safety guards (`LeftoverScanner.IsProtectedDirectory`, `LeftoverScanner.IsProtectedKey`, reparse-point checks, or backup-before-delete behavior).
- Test both Light and Dark themes (and RTL Arabic layout when modifying XAML).
- Verify that `dotnet build Purgo -c Release` succeeds with 0 warnings and 0 errors before opening a Pull Request.

## Reporting Bugs

Please open an issue using the **Bug Report** template and include:
- Windows version and architecture
- Purgo version
- Steps to reproduce
- Relevant lines from `C:\ProgramData\Purgo\purgo.log` (if available)
