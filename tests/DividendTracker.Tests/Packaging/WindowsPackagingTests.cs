using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace DividendTracker.Tests.Packaging;

public sealed class WindowsPackagingTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ZeroCoolDividendTracker.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate ZeroCoolDividendTracker.sln from test base directory.");
    }

    [Fact]
    public void MauiProject_IsConfiguredForUnpackagedSelfContainedWindowsDeployment()
    {
        // Arrange
        var projectPath = Path.Combine(RepoRoot, "src", "DividendTracker.Maui", "DividendTracker.Maui.csproj");
        File.Exists(projectPath).Should().BeTrue();
        var doc = XDocument.Load(projectPath);

        // Act
        var windowsPackageType = doc.Descendants("WindowsPackageType").Select(e => e.Value.Trim()).FirstOrDefault();
        var windowsAppSdkSelfContained = doc.Descendants("WindowsAppSDKSelfContained")
            .FirstOrDefault(e => string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));

        // Assert
        windowsPackageType.Should().Be("None");
        windowsAppSdkSelfContained.Should().NotBeNull();
        var condition = windowsAppSdkSelfContained!.Attribute("Condition")?.Value
            ?? windowsAppSdkSelfContained.Parent?.Attribute("Condition")?.Value
            ?? string.Empty;
        condition.Should().Contain("windows", Exactly.Once());
    }

    [Fact]
    public void MauiWindowsHost_ObeysAppDataGuardrails_AndInitializesSqliteAsyncOnStartup()
    {
        // Arrange
        var mauiDir = Path.Combine(RepoRoot, "src", "DividendTracker.Maui");
        var csFiles = Directory.GetFiles(mauiDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                           !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var mauiProgramContent = File.ReadAllText(Path.Combine(mauiDir, "MauiProgram.cs"));
        var appXamlCsContent = File.ReadAllText(Path.Combine(mauiDir, "App.xaml.cs"));
        var winAppXamlCsContent = File.ReadAllText(Path.Combine(mauiDir, "Platforms", "Windows", "App.xaml.cs"));
        var mainPageXamlCsContent = File.ReadAllText(Path.Combine(mauiDir, "MainPage.xaml.cs"));
        var mainPageXamlContent = File.ReadAllText(Path.Combine(mauiDir, "MainPage.xaml"));

        // Act & Assert — No forbidden MSIX-only APIs anywhere in MAUI sources
        foreach (var file in csFiles)
        {
            var content = File.ReadAllText(file);
            content.Should().NotContain("Windows.ApplicationModel.Package.Current", because: $"MSIX-only API found in {file}");
            content.Should().NotContain("ApplicationData.Current", because: $"MSIX-only API found in {file}");
        }

        // Assert — Both SQLite DB and WebView2 UserDataFolder resolve under LocalApplicationData
        mauiProgramContent.Should().Contain("Environment.SpecialFolder.LocalApplicationData");
        mauiProgramContent.Should().Contain("dividend-tracker.db");
        winAppXamlCsContent.Should().Contain("Environment.SpecialFolder.LocalApplicationData");
        winAppXamlCsContent.Should().Contain("WEBVIEW2_USER_DATA_FOLDER");
        mainPageXamlCsContent.Should().Contain("Environment.SpecialFolder.LocalApplicationData");
        mainPageXamlCsContent.Should().Contain("UserDataFolder");

        // Assert — Non-blocking async SQLite initialization wired through App -> MainPage
        appXamlCsContent.Should().Contain("IDatabaseInitializer");
        mainPageXamlCsContent.Should().Contain("IDatabaseInitializer");
        mainPageXamlCsContent.Should().Contain("InitializeAsync");
        mainPageXamlCsContent.Should().Contain("RootComponents.Add");
        mainPageXamlContent.Should().NotContain("RootComponent ", because: "Routes should be mounted after InitializeAsync completes");

        foreach (var startupSource in new[] { appXamlCsContent, mainPageXamlCsContent })
        {
            startupSource.Should().NotContain(".Result");
            startupSource.Should().NotContain(".Wait(");
            startupSource.Should().NotContain(".GetAwaiter().GetResult()");
        }
    }

    [Fact]
    public void WixProjectAndPackageWxs_DefineValidPerMachineX64Msi_WithMajorUpgradeAndStartMenuShortcut()
    {
        // Arrange
        var wixProjPath = Path.Combine(RepoRoot, "installer", "DividendTracker.Setup", "DividendTracker.Setup.wixproj");
        var packageWxsPath = Path.Combine(RepoRoot, "installer", "DividendTracker.Setup", "Package.wxs");

        File.Exists(wixProjPath).Should().BeTrue();
        File.Exists(packageWxsPath).Should().BeTrue();

        var wixProjDoc = XDocument.Load(wixProjPath);
        var wxsDoc = XDocument.Load(packageWxsPath);
        XNamespace wixNs = "http://wixtoolset.org/schemas/v4/wxs";

        // Act & Assert — .wixproj
        wixProjDoc.Root?.Attribute("Sdk")?.Value.Should().Be("WixToolset.Sdk/7.0.1");
        wixProjDoc.Descendants("OutputType").Select(e => e.Value.Trim()).Should().Contain("Package");
        wixProjDoc.Descendants("InstallerPlatform").Select(e => e.Value.Trim()).Should().Contain("x64");

        // Act & Assert — Package.wxs
        var package = wxsDoc.Root?.Element(wixNs + "Package");
        package.Should().NotBeNull();
        Guid.TryParse(package!.Attribute("UpgradeCode")?.Value, out _).Should().BeTrue();
        package.Attribute("Scope")?.Value.Should().Be("perMachine");

        package.Element(wixNs + "MajorUpgrade").Should().NotBeNull();

        var mediaTemplate = package.Element(wixNs + "MediaTemplate");
        mediaTemplate.Should().NotBeNull();
        mediaTemplate!.Attribute("EmbedCab")?.Value.Should().Be("yes");

        var programFilesDir = package.Descendants(wixNs + "StandardDirectory")
            .FirstOrDefault(e => e.Attribute("Id")?.Value == "ProgramFiles64Folder");
        programFilesDir.Should().NotBeNull();
        programFilesDir!.Descendants(wixNs + "Directory")
            .Any(e => e.Attribute("Id")?.Value == "INSTALLFOLDER")
            .Should().BeTrue();

        var filesElement = package.Descendants(wixNs + "Files").FirstOrDefault();
        filesElement.Should().NotBeNull();
        filesElement!.Attribute("Include")?.Value.Should().Contain("PublishDir");
        filesElement.Elements(wixNs + "Exclude")
            .Any(e => (e.Attribute("Files")?.Value ?? string.Empty).Contains("*.pdb", StringComparison.OrdinalIgnoreCase))
            .Should().BeTrue();

        var shortcut = package.Descendants(wixNs + "Shortcut").FirstOrDefault();
        shortcut.Should().NotBeNull();
        shortcut!.Attribute("Target")?.Value.Should().Contain("DividendTracker.Maui.exe");

        var shortcutComponent = shortcut.Parent;
        shortcutComponent.Should().NotBeNull();
        shortcutComponent!.Element(wixNs + "RemoveFolder").Should().NotBeNull();
        var regKeyPath = shortcutComponent.Element(wixNs + "RegistryValue");
        regKeyPath.Should().NotBeNull();
        regKeyPath!.Attribute("Root")?.Value.Should().Be("HKCU");
        regKeyPath.Attribute("KeyPath")?.Value.Should().Be("yes");
    }

    [Fact]
    public void WindowsMsiBuildScript_PublishesUnpackagedMauiWinX64_AndBuildsWixInstaller()
    {
        // Arrange
        var scriptPath = Path.Combine(RepoRoot, "scripts", "build-windows-msi.ps1");
        File.Exists(scriptPath).Should().BeTrue();

        // Act
        var content = File.ReadAllText(scriptPath);

        // Assert
        content.Should().Contain("dotnet publish");
        content.Should().Contain("DividendTracker.Maui.csproj");
        content.Should().Contain("net10.0-windows10.0.19041.0");
        content.Should().Contain("win-x64");
        content.Should().Contain("RuntimeIdentifierOverride=");
        content.Should().Contain("WindowsPackageType=None");
        content.Should().Contain("WindowsAppSDKSelfContained=true");
        content.Should().Contain("dotnet build");
        content.Should().Contain("DividendTracker.Setup.wixproj");
        content.Should().Contain("PublishDir=");
        content.Should().Contain("PackageVersion=");
    }
}
