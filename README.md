# FS Browser

Chromium-based Windows 11 browser built with **C#**, **WinUI 3** (`Microsoft.WindowsAppSDK`), and **Microsoft Edge WebView2**.

## Environment & Dependencies

Verified on target machine:
- **OS**: Windows 11 (NT 10.0.26300.0, x64)
- **.NET SDK**: .NET 8.0 (`8.0.428`)
- **UI Framework**: WinUI 3 via `Microsoft.WindowsAppSDK` (`1.6.*`) & `Microsoft.Windows.SDK.BuildTools` (`10.0.26100.*`)
- **Browser Engine**: Microsoft Edge WebView2 Runtime (`158.0.4370.33`)

## Build & Run (VS Code / Terminal)

Open `D:\Desktop\My\FSBrowser` in VS Code and press **F5** (or run `Ctrl+Shift+B` to build), or run from PowerShell:

```powershell
dotnet build -p:Platform=x64
dotnet run -p:Platform=x64
```

## Current Status — Milestone 1 (Working Browser)

Implemented:
- WinUI 3 desktop application with custom extended title bar (`ExtendsContentIntoTitleBar`)
- Premium deep-charcoal & subtle champagne-gold dark theme (`Themes/BrandColors.xaml`)
- Multi-tab browsing with tab creation, switching, and closing (`Models/BrowserTab.cs`)
- Real WebView2 integration with persistent default profile (`%LOCALAPPDATA%\FSBrowser\Profiles\Default`)
- Address/search bar with safe URL scheme validation (`Services/NavigationHelper.cs`)
- Back, Forward, Reload/Stop, Home controls, and HTTPS security indicator
- Champagne-gold loading progress bar driven by real WebView2 navigation events, respecting Windows reduced-motion settings
- Error overlay with retry action on failed navigation
- Keyboard shortcuts (`Ctrl+T`, `Ctrl+W`, `Ctrl+L`, `Alt+D`, `Ctrl+R`, `F5`, `Alt+Left`, `Alt+Right`, `Ctrl+Tab`)
