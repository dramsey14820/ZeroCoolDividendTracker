# Slice 10: Windows Desktop WiX MSI Installer & MAUI Startup Hardening

- **Status**: `Done`
- **Risk**: `High`
- **Owner / Stage**: Stage 2 (Gemini Mini-Spec) -> Stages 3–5 (Local Ollama) -> Stage 6 (Two-Tier Review)

---

## 1. Scope & Target Files

### In Scope
- Harden `DividendTracker.Maui` for unpackaged Windows Desktop distribution:
  - Configure `<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>` (conditioned on Windows target) alongside existing `<WindowsPackageType>None</WindowsPackageType>` in `DividendTracker.Maui.csproj` so the installed app runs without requiring a separate Windows App Runtime installer.
  - Initialize the local SQLite schema cleanly on MAUI startup via `IDatabaseInitializer.InitializeAsync()` (non-blocking async lifecycle in `MainPage.xaml.cs` / `App.xaml.cs`) before mounting the Blazor `Routes` component, ensuring a clean Windows or Android first launch never hits missing SQLite tables.
- Create a WiX Toolset v7 SDK-style MSI installer project (`installer/DividendTracker.Setup/`):
  - `installer/Directory.Build.props`: Isolate installer MSBuild properties from C#-only root analyzer properties while preserving `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.
  - `installer/DividendTracker.Setup/DividendTracker.Setup.wixproj`: Uses `WixToolset.Sdk/7.0.1`, `<OutputType>Package</OutputType>`, `<InstallerPlatform>x64</InstallerPlatform>`, and parameterized `PublishDir` + `PackageVersion`.
  - `installer/DividendTracker.Setup/Package.wxs`: Installs the self-contained unpackaged `win-x64` MAUI publish output into `ProgramFiles64Folder\ZeroCool Dividend Tracker`, embeds the CAB (`MediaTemplate EmbedCab="yes"`), configures `MajorUpgrade` with a fixed `UpgradeCode`, creates a Start Menu shortcut (`DividendTracker.Maui.exe`) with clean ICE-compliant uninstall, and preserves `%LOCALAPPDATA%\ZeroCoolDividendTracker` user data across upgrades/uninstalls.
- Create an end-to-end Windows MSI build script (`scripts/build-windows-msi.ps1`) that:
  1. Publishes `src/DividendTracker.Maui/DividendTracker.Maui.csproj` for `net10.0-windows10.0.19041.0` (`win-x64`, `Release`, `--self-contained true`, `WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, `DebugType=None`, `DebugSymbols=false`).
  2. Builds `installer/DividendTracker.Setup/DividendTracker.Setup.wixproj` against that publish output.
  3. Copies the resulting `.msi` to `artifacts/installer/ZeroCoolDividendTracker-<Version>-win-x64.msi`.
- Add automated xUnit + FluentAssertions packaging & MAUI compliance tests in `tests/DividendTracker.Tests/Packaging/WindowsPackagingTests.cs`.

### Out of Scope
- Code signing certificates (Authenticode `.pfx` / EV timestamping)
- MSIX / Microsoft Store packaging (explicitly prohibited by constitution)
- Auto-updater / Sparkle / Velopack update feeds
- Adding `.wixproj` to `ZeroCoolDividendTracker.sln` *(kept standalone so `dotnet build` / `dotnet test` stays fast and never blocks on publishing MAUI or WiX EULA on non-Windows environments)*
- Android APK / AAB signing & Play Store publishing

### Target Files
- **Create**:
  - `installer/Directory.Build.props`
  - `installer/DividendTracker.Setup/DividendTracker.Setup.wixproj`
  - `installer/DividendTracker.Setup/Package.wxs`
  - `scripts/build-windows-msi.ps1`
  - `tests/DividendTracker.Tests/Packaging/WindowsPackagingTests.cs`
- **Modify**:
  - `src/DividendTracker.Maui/DividendTracker.Maui.csproj` *(add `<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>` for Windows target and ensure `Version` / `ApplicationDisplayVersion` consistency)*
  - `src/DividendTracker.Maui/App.xaml.cs` *(inject `IDatabaseInitializer` and pass it into `new MainPage(_databaseInitializer)` inside `CreateWindow`)*
  - `src/DividendTracker.Maui/MainPage.xaml` *(remove static `RootComponent` so `MainPage.xaml.cs` mounts `Routes` after async SQLite initialization completes)*
  - `src/DividendTracker.Maui/MainPage.xaml.cs` *(await `IDatabaseInitializer.InitializeAsync()` in `OnAppearing` before adding `Routes` to `blazorWebView.RootComponents`, preserving `WebView2` `UserDataFolder` in `%LOCALAPPDATA%`)*

---

## 2. Data Contracts / Packaging Specifications / Guardrails

### Required Namespaces, Tools & Packages
- **WiX Toolset**: `WixToolset.Sdk/7.0.1` *(already installed/cached on this machine; note: WiX v7 requires a one-time user EULA acceptance via `wix eula accept wix7` before building an `.msi`)*.
- **Test Namespaces**:
  - `System.Xml.Linq`
  - `FluentAssertions`
  - `Xunit`
- **MAUI Namespaces**:
  - `DividendTracker.Core.Infrastructure.Persistence`
  - `Microsoft.AspNetCore.Components.WebView`
  - `Microsoft.AspNetCore.Components.WebView.Maui`
  - `Microsoft.Extensions.Logging`
- **Analyzer & Safety Notes (`-warnaserror`, `AnalysisLevel=latest-recommended`)**:
  - Never block on async code in `App.xaml.cs` or `MainPage.xaml.cs` (no `.Wait()`, `.Result`, or `.GetAwaiter().GetResult()`).
  - Never call MSIX-only APIs (`Windows.ApplicationModel.Package.Current`, `ApplicationData.Current`).
  - Never write SQLite DB or WebView2 user data into `Program Files`; always use `Environment.SpecialFolder.LocalApplicationData` on Windows (`ZeroCoolDividendTracker\dividend-tracker.db` and `ZeroCoolDividendTracker\WebView2`).
  - Note: `tests/DividendTracker.Tests` targets `net10.0` and does NOT directly project-reference `DividendTracker.Maui`; `WindowsPackagingTests` validates packaging, XML schema, project properties, and source guardrails directly from repository files relative to the solution root.

### MAUI Startup Initialization Contract (`App.xaml.cs` & `MainPage.xaml.cs`)
```csharp
// src/DividendTracker.Maui/App.xaml.cs
using DividendTracker.Core.Infrastructure.Persistence;

namespace DividendTracker.Maui;

public partial class App : Application
{
    private readonly IDatabaseInitializer _databaseInitializer;

    public App(IDatabaseInitializer databaseInitializer)
    {
        ArgumentNullException.ThrowIfNull(databaseInitializer);
        _databaseInitializer = databaseInitializer;
        InitializeComponent();
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        return new Window(new MainPage(_databaseInitializer)) { Title = "ZeroCool Dividend Tracker" };
    }
}
```

```csharp
// src/DividendTracker.Maui/MainPage.xaml.cs
using DividendTracker.Core.Infrastructure.Persistence;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.Maui;

namespace DividendTracker.Maui;

public partial class MainPage : ContentPage
{
    private readonly IDatabaseInitializer _databaseInitializer;
    private bool _isMounted;

    public MainPage(IDatabaseInitializer databaseInitializer)
    {
        ArgumentNullException.ThrowIfNull(databaseInitializer);
        _databaseInitializer = databaseInitializer;
        InitializeComponent();
        blazorWebView.BlazorWebViewInitializing += OnBlazorWebViewInitializing;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (_isMounted)
        {
            return;
        }

        _isMounted = true;

        try
        {
            await _databaseInitializer.InitializeAsync().ConfigureAwait(true);
            blazorWebView.RootComponents.Add(new RootComponent
            {
                Selector = "#app",
                ComponentType = typeof(DividendTracker.Shared.UI.Routes),
            });
        }
        catch (Exception ex)
        {
            _isMounted = false;
            await DisplayAlertAsync("Startup Error", $"Failed to initialize local database: {ex.Message}", "OK")
                .ConfigureAwait(true);
        }
    }

    private static void OnBlazorWebViewInitializing(object? sender, BlazorWebViewInitializingEventArgs e)
    {
#if WINDOWS
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userDataFolder = Path.Combine(localAppData, "ZeroCoolDividendTracker", "WebView2");
        Directory.CreateDirectory(userDataFolder);
        e.UserDataFolder = userDataFolder;
#endif
    }
}
```

### WiX v7 Project & Package Authoring Contract

```xml
<!-- installer/Directory.Build.props -->
<Project>
  <PropertyGroup>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
</Project>
```

```xml
<!-- installer/DividendTracker.Setup/DividendTracker.Setup.wixproj -->
<Project Sdk="WixToolset.Sdk/7.0.1">
  <PropertyGroup>
    <OutputType>Package</OutputType>
    <InstallerPlatform>x64</InstallerPlatform>
    <OutputName>ZeroCoolDividendTracker</OutputName>
    <PackageVersion Condition="'$(PackageVersion)' == ''">1.0.0</PackageVersion>
    <PublishDir Condition="'$(PublishDir)' == ''">$(MSBuildThisFileDirectory)..\..\artifacts\publish\win-x64</PublishDir>
    <DefineConstants>PublishDir=$(PublishDir);PackageVersion=$(PackageVersion)</DefineConstants>
  </PropertyGroup>
</Project>
```

```xml
<!-- installer/DividendTracker.Setup/Package.wxs -->
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
  <Package Name="ZeroCool Dividend Tracker"
           Manufacturer="ZeroCool"
           Version="$(var.PackageVersion)"
           UpgradeCode="E4C7A9B2-6F18-4D3A-9C2E-8B51A4D70F63"
           Scope="perMachine">

    <MajorUpgrade DowngradeErrorMessage="A newer version of [ProductName] is already installed."
                  AllowSameVersionUpgrades="yes" />

    <MediaTemplate EmbedCab="yes" />

    <StandardDirectory Id="ProgramFiles64Folder">
      <Directory Id="INSTALLFOLDER" Name="ZeroCool Dividend Tracker" />
    </StandardDirectory>

    <StandardDirectory Id="ProgramMenuFolder">
      <Directory Id="ApplicationProgramsFolder" Name="ZeroCool Dividend Tracker" />
    </StandardDirectory>

    <Feature Id="MainApplication" Title="ZeroCool Dividend Tracker" Level="1">
      <ComponentGroupRef Id="AppFiles" />
      <ComponentRef Id="StartMenuShortcutComponent" />
    </Feature>

    <ComponentGroup Id="AppFiles" Directory="INSTALLFOLDER">
      <Files Include="$(var.PublishDir)\**">
        <Exclude Files="$(var.PublishDir)\**\*.pdb" />
      </Files>
    </ComponentGroup>

    <Component Id="StartMenuShortcutComponent"
               Directory="ApplicationProgramsFolder"
               Guid="9A3D5E14-2B7F-4A86-B1C0-5D4E8F92A617">
      <Shortcut Id="ApplicationStartMenuShortcut"
                Name="ZeroCool Dividend Tracker"
                Description="Track dividend portfolios, payouts, DRIP, and yield analytics"
                Target="[INSTALLFOLDER]DividendTracker.Maui.exe"
                WorkingDirectory="INSTALLFOLDER" />
      <RemoveFolder Id="RemoveApplicationProgramsFolder" On="uninstall" />
      <RegistryValue Root="HKCU"
                     Key="Software\ZeroCool\ZeroCoolDividendTracker"
                     Name="installed"
                     Type="integer"
                     Value="1"
                     KeyPath="yes" />
    </Component>
  </Package>
</Wix>
```

### Build Script Contract (`scripts/build-windows-msi.ps1`)
- Parameters:
  - `[string]$Configuration = 'Release'`
  - `[string]$Version = '1.0.0'`
  - `[string]$Runtime = 'win-x64'`
  - `[string]$OutputDir = 'artifacts/installer'`
- Steps:
  1. Verify running on Windows and validate `$Version` matches `^\d+\.\d+\.\d+(\.\d+)?$`.
  2. Clean staging publish directory `artifacts/publish/$Runtime`.
  3. Run `dotnet publish src/DividendTracker.Maui/DividendTracker.Maui.csproj -f net10.0-windows10.0.19041.0 -c $Configuration -r $Runtime --self-contained true -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true -p:DebugType=None -p:DebugSymbols=false -p:ApplicationDisplayVersion=$Version -o <fullPublishPath>`.
  4. Run `dotnet build installer/DividendTracker.Setup/DividendTracker.Setup.wixproj -c $Configuration -p:PublishDir=<fullPublishPath> -p:PackageVersion=$Version` (surface a clear hint to run `wix eula accept wix7` if WIX7015 is returned).
  5. Copy generated `.msi` to `$OutputDir/ZeroCoolDividendTracker-$Version-$Runtime.msi` and print the final path and size.

---

## 3. Behavioral Acceptance Criteria (Gherkin)

```gherkin
Feature: Windows Desktop WiX MSI Packaging and MAUI Startup Hardening

  Scenario: MAUI project is configured for unpackaged self-contained Windows deployment
    Given the DividendTracker.Maui.csproj project file
    When its MSBuild properties are inspected
    Then WindowsPackageType is set to None
    And WindowsAppSDKSelfContained is set to true for the Windows target framework

  Scenario: MAUI Windows host obeys WiX AppData guardrails and initializes SQLite on startup
    Given the DividendTracker.Maui source files
    When MauiProgram.cs, App.xaml.cs, and MainPage.xaml.cs are inspected
    Then no MSIX-only APIs (Windows.ApplicationModel.Package.Current or ApplicationData.Current) are referenced
    And both the SQLite database path and WebView2 UserDataFolder resolve under SpecialFolder.LocalApplicationData
    And MainPage invokes IDatabaseInitializer.InitializeAsync without blocking async calls (.Result, .Wait, or .GetAwaiter().GetResult)

  Scenario: WiX v7 project and Package.wxs define a valid per-machine x64 MSI with MajorUpgrade and Start Menu shortcut
    Given installer/DividendTracker.Setup/DividendTracker.Setup.wixproj and Package.wxs
    When both XML documents are parsed
    Then the wixproj targets WixToolset.Sdk/7.0.1 with OutputType Package and InstallerPlatform x64
    And Package.wxs defines a fixed UpgradeCode GUID, MajorUpgrade, MediaTemplate with EmbedCab yes, ProgramFiles64Folder INSTALLFOLDER, wildcard Files harvesting excluding pdb files, and a Start Menu shortcut targeting DividendTracker.Maui.exe with RemoveFolder and HKCU RegistryValue KeyPath

  Scenario: Windows MSI build script publishes unpackaged MAUI win-x64 output and builds the WiX installer
    Given scripts/build-windows-msi.ps1
    When the script content is inspected
    Then it publishes DividendTracker.Maui.csproj with net10.0-windows10.0.19041.0, win-x64, self-contained true, WindowsPackageType=None, and WindowsAppSDKSelfContained=true
    And it builds installer/DividendTracker.Setup/DividendTracker.Setup.wixproj passing PublishDir and PackageVersion
```

---

## 4. Implementation Subtasks

- [x] **Red**: Generate xUnit + FluentAssertions tests in `tests/DividendTracker.Tests/Packaging/WindowsPackagingTests.cs` covering all Gherkin scenarios (`qwen2.5-coder:7b`)
- [x] **Green**: Update `DividendTracker.Maui` (`csproj`, `App.xaml.cs`, `MainPage.xaml`, `MainPage.xaml.cs`) and create `installer/Directory.Build.props`, `installer/DividendTracker.Setup/DividendTracker.Setup.wixproj`, `installer/DividendTracker.Setup/Package.wxs`, and `scripts/build-windows-msi.ps1` (`qwen2.5-coder:7b`)
- [x] **Verify**: Pass `.\.ai\verify-slice.ps1` (`dotnet build -warnaserror` + `dotnet test`) and verify real `.msi` generation via `.\scripts\build-windows-msi.ps1` (after one-time `wix eula accept wix7`)
- [x] **Pass-1 Review**: Run local `qwen3.5:9b` review on `git diff --staged` *(estimated ~10.1k tokens exceeded 8192 cap / HTTP 400; full diff audited in Pass-2)*
- [x] **Pass-2 Audit**: Submit `git diff --staged` for Gemini architectural & security sign-off *(PASS)*
