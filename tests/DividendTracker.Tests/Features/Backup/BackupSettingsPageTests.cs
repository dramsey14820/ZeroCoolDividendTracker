using Bunit;
using DividendTracker.Core.Features.Backup;
using DividendTracker.Core.Features.MarketData;
using DividendTracker.Shared.UI.Pages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace DividendTracker.Tests.Features.Backup;

public sealed class BackupSettingsPageTests : BunitContext
{
    [Fact]
    public void SettingsPage_ExportsJsonBackup_AndImportsWithSelectedMode()
    {
        // Arrange
        var marketDataService = Substitute.For<IMarketDataService>();
        marketDataService.GetSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(new MarketDataSettingsDto(MarketDataProviderType.YahooFinance, string.Empty, 15));

        var exportedJson = "{\"schemaVersion\":1,\"portfolios\":[]}";
        var backupService = Substitute.For<IBackupService>();
        backupService.ExportJsonAsync(Arg.Any<CancellationToken>())
            .Returns(exportedJson);
        backupService.ImportJsonAsync(Arg.Any<string>(), Arg.Any<BackupImportMode>(), Arg.Any<CancellationToken>())
            .Returns(new BackupImportResultDto(BackupImportMode.Replace, 2, 3, 4, 5, 6, 7, 1, 0));

        Services.AddSingleton(marketDataService);
        Services.AddSingleton(backupService);

        // Act — Render & Export
        var cut = Render<Settings>();
        cut.Find("#export-backup-btn").Click();

        // Assert Export
        backupService.Received(1).ExportJsonAsync(Arg.Any<CancellationToken>());
        cut.Find("#backup-export-json").GetAttribute("value").Should().Be(exportedJson);
        cut.Find("#download-backup-link").GetAttribute("href").Should().StartWith("data:application/json;charset=utf-8,");

        // Act — Select Replace mode, enter JSON, and Import
        cut.Find("#backup-import-mode").Change(BackupImportMode.Replace.ToString());
        cut.Find("#backup-import-json").Change(exportedJson);
        cut.Find("#import-backup-btn").Click();

        // Assert Import
        backupService.Received(1).ImportJsonAsync(exportedJson, BackupImportMode.Replace, Arg.Any<CancellationToken>());
        cut.Markup.Should().Contain("2");
        cut.Markup.Should().Contain("5");
    }
}
