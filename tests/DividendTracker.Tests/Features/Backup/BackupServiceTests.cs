using System.Text.Json;
using DividendTracker.Core.Features.Backup;
using DividendTracker.Core.Features.Dividends;
using DividendTracker.Core.Features.Holdings;
using DividendTracker.Core.Features.MarketData;
using DividendTracker.Core.Features.Portfolios;
using DividendTracker.Core.Features.Securities;
using DividendTracker.Core.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace DividendTracker.Tests.Features.Backup;

public sealed class BackupServiceTests : IDisposable
{
    private sealed class ControllableTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _utcNow;

        public ControllableTimeProvider(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed record TestDbContext(
        BackupService Backup,
        PortfolioService Portfolios,
        SecurityService Securities,
        HoldingService Holdings,
        DividendService Dividends,
        MarketDataService MarketData);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(),
        $"zcdt_backup_tests_{Guid.NewGuid():N}");

    private async Task<TestDbContext> CreateContextAsync()
    {
        var dbPath = Path.Combine(_tempDirectory, $"{Guid.NewGuid():N}.db");
        var factory = new SqliteConnectionFactory(new SqliteOptions($"Data Source={dbPath}"));
        var initializer = new SqliteDatabaseInitializer(factory);
        await initializer.InitializeAsync();

        var clock = new ControllableTimeProvider(new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero));
        var yahooProvider = Substitute.For<IMarketDataProvider>();
        yahooProvider.ProviderType.Returns(MarketDataProviderType.YahooFinance);
        yahooProvider.DisplayName.Returns("Yahoo Finance");
        yahooProvider.RequiresApiKey.Returns(false);

        return new TestDbContext(
            new BackupService(factory, clock),
            new PortfolioService(factory, clock),
            new SecurityService(factory, clock),
            new HoldingService(factory),
            new DividendService(factory),
            new MarketDataService(factory, [yahooProvider], clock));
    }

    private static async Task<SecurityDto> CreateSecurityAsync(
        SecurityService securityService,
        string symbol,
        string name,
        decimal lastPrice)
    {
        var lookups = await securityService.GetLookupsAsync();
        return await securityService.CreateSecurityAsync(new CreateSecurityRequest(
            symbol,
            name,
            lookups.InvestmentTypes[0].Id,
            lookups.IndustryTypes[0].Id,
            lookups.SectorTypes[0].Id,
            lastPrice));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ExportJsonAsync_SerializesAllPortfolioData_AndExcludesSecretApiKeys()
    {
        // Arrange
        var ctx = await CreateContextAsync();
        var portfolio = await ctx.Portfolios.CreatePortfolioAsync(new CreatePortfolioRequest("Core", "Primary portfolio", false));
        var account = await ctx.Portfolios.CreateAccountAsync(new CreateAccountRequest(portfolio.Id, "Taxable", "Taxable"));
        var security = await CreateSecurityAsync(ctx.Securities, "SCHD", "Schwab US Dividend Equity ETF", 82.50m);
        var holding = await ctx.Holdings.CreateHoldingAsync(new CreateHoldingRequest(portfolio.Id, account.Id, security.Id, true));
        await ctx.Holdings.CreateMarketBuyAsync(new CreateMarketBuyRequest(holding.Id, 10m, 80.00m, new DateOnly(2026, 1, 10)));
        await ctx.Dividends.RecordDividendAsync(new RecordDividendRequest(
            holding.Id,
            new DateOnly(2026, 3, 25),
            new DateOnly(2026, 3, 20),
            7.50m,
            true,
            "Q1 DRIP",
            0.0909m,
            82.50m));
        await ctx.MarketData.SaveSettingsAsync(new UpdateMarketDataSettingsRequest(
            MarketDataProviderType.Finnhub,
            "super-secret-api-key",
            30));

        // Act
        var json = await ctx.Backup.ExportJsonAsync();

        // Assert
        json.Should().NotContain("super-secret-api-key");

        var doc = JsonSerializer.Deserialize<BackupDocumentDto>(json, JsonOptions);
        doc.Should().NotBeNull();
        doc!.SchemaVersion.Should().Be(1);
        doc.Portfolios.Should().ContainSingle(p => p.Name == "Core");
        doc.Accounts.Should().ContainSingle(a => a.Name == "Taxable");
        doc.Securities.Should().ContainSingle(s => s.Symbol == "SCHD" && s.LastPrice == 82.50m);
        doc.Holdings.Should().ContainSingle(h => h.IsDripEnabled);
        doc.DividendPayments.Should().ContainSingle(d => d.Amount == 7.50m && d.IsReinvested);
        doc.MarketBuys.Should().HaveCount(2);
        doc.MarketBuys.Should().ContainSingle(b => b.IsDrip && b.DividendPaymentId != null);
        doc.AppSettings.Should().Contain(s => s.Key == "MarketData.Provider" && s.Value == nameof(MarketDataProviderType.Finnhub));
        doc.AppSettings.Should().NotContain(s => s.Key == "MarketData.ApiKey");
    }

    [Fact]
    public async Task ImportJsonAsync_ReplaceMode_RestoresFullBackup_PreservesDripLinks_AndPreservesApiKey()
    {
        // Arrange — build source backup
        var source = await CreateContextAsync();
        var srcPortfolio = await source.Portfolios.CreatePortfolioAsync(new CreatePortfolioRequest("Dividend Growth", "Long-term", false));
        var srcAccount = await source.Portfolios.CreateAccountAsync(new CreateAccountRequest(srcPortfolio.Id, "Roth IRA", "Roth"));
        var srcSecurity = await CreateSecurityAsync(source.Securities, "O", "Realty Income", 58.00m);
        var srcHolding = await source.Holdings.CreateHoldingAsync(new CreateHoldingRequest(srcPortfolio.Id, srcAccount.Id, srcSecurity.Id, true));
        await source.Holdings.CreateMarketBuyAsync(new CreateMarketBuyRequest(srcHolding.Id, 20m, 55.00m, new DateOnly(2026, 1, 5)));
        await source.Dividends.RecordDividendAsync(new RecordDividendRequest(
            srcHolding.Id,
            new DateOnly(2026, 2, 15),
            new DateOnly(2026, 2, 1),
            5.20m,
            true,
            "Feb DRIP",
            0.0897m,
            58.00m));
        var backupJson = await source.Backup.ExportJsonAsync();

        // Arrange — target database with different pre-existing data + its own API key
        var target = await CreateContextAsync();
        var oldPortfolio = await target.Portfolios.CreatePortfolioAsync(new CreatePortfolioRequest("Old Portfolio", "", false));
        await target.Portfolios.CreateAccountAsync(new CreateAccountRequest(oldPortfolio.Id, "Old Account", "Taxable"));
        await CreateSecurityAsync(target.Securities, "OLD", "Old Corp", 10.00m);
        await target.MarketData.SaveSettingsAsync(new UpdateMarketDataSettingsRequest(
            MarketDataProviderType.Finnhub,
            "target-local-secret-key",
            20));

        // Act
        var result = await target.Backup.ImportJsonAsync(backupJson, BackupImportMode.Replace);

        // Assert
        result.Mode.Should().Be(BackupImportMode.Replace);
        result.PortfoliosImported.Should().Be(1);
        result.AccountsImported.Should().Be(1);
        result.SecuritiesImported.Should().Be(1);
        result.HoldingsImported.Should().Be(1);
        result.DividendPaymentsImported.Should().Be(1);
        result.MarketBuysImported.Should().Be(2);

        var portfolios = await target.Portfolios.GetPortfoliosAsync();
        portfolios.Should().ContainSingle(p => p.Name == "Dividend Growth");
        portfolios[0].Accounts.Should().ContainSingle(a => a.Name == "Roth IRA");

        var securities = await target.Securities.GetSecuritiesAsync();
        securities.Should().ContainSingle(s => s.Symbol == "O");

        var holdings = await target.Holdings.GetHoldingsAsync(portfolios[0].Id);
        holdings.Should().ContainSingle();
        var dividends = await target.Dividends.GetDividendsAsync(holdingId: holdings[0].Id);
        dividends.Should().ContainSingle(d => d.Amount == 5.20m && d.IsReinvested);
        var dripBuy = holdings[0].MarketBuys.Should().ContainSingle(b => b.IsDrip).Subject;
        dripBuy.DividendPaymentId.Should().Be(dividends[0].Id);

        var settings = await target.MarketData.GetSettingsAsync();
        settings.ApiKey.Should().Be("target-local-secret-key");
    }

    [Fact]
    public async Task ImportJsonAsync_MergeMode_AddsNewRecords_AndSkipsExistingDuplicates()
    {
        // Arrange — source backup has "Core"/"SCHD" (same dividend) + new "Income"/"O"
        var source = await CreateContextAsync();
        var corePortfolio = await source.Portfolios.CreatePortfolioAsync(new CreatePortfolioRequest("Core", "", false));
        var coreAccount = await source.Portfolios.CreateAccountAsync(new CreateAccountRequest(corePortfolio.Id, "Taxable", "Taxable"));
        var schd = await CreateSecurityAsync(source.Securities, "SCHD", "Schwab ETF", 82.00m);
        var coreHolding = await source.Holdings.CreateHoldingAsync(new CreateHoldingRequest(corePortfolio.Id, coreAccount.Id, schd.Id, false));
        await source.Dividends.RecordDividendAsync(new RecordDividendRequest(
            coreHolding.Id,
            new DateOnly(2026, 3, 25),
            new DateOnly(2026, 3, 20),
            12.00m,
            false,
            "Q1"));

        var incomePortfolio = await source.Portfolios.CreatePortfolioAsync(new CreatePortfolioRequest("Income", "", false));
        var incomeAccount = await source.Portfolios.CreateAccountAsync(new CreateAccountRequest(incomePortfolio.Id, "IRA", "IRA"));
        var realty = await CreateSecurityAsync(source.Securities, "O", "Realty Income", 58.00m);
        await source.Holdings.CreateHoldingAsync(new CreateHoldingRequest(incomePortfolio.Id, incomeAccount.Id, realty.Id, false));

        var backupJson = await source.Backup.ExportJsonAsync();

        // Arrange — target already contains "Core"/"SCHD" with the same dividend
        var target = await CreateContextAsync();
        var targetCore = await target.Portfolios.CreatePortfolioAsync(new CreatePortfolioRequest("Core", "", false));
        var targetAccount = await target.Portfolios.CreateAccountAsync(new CreateAccountRequest(targetCore.Id, "Taxable", "Taxable"));
        var targetSchd = await CreateSecurityAsync(target.Securities, "SCHD", "Schwab ETF", 82.00m);
        var targetHolding = await target.Holdings.CreateHoldingAsync(new CreateHoldingRequest(targetCore.Id, targetAccount.Id, targetSchd.Id, false));
        await target.Dividends.RecordDividendAsync(new RecordDividendRequest(
            targetHolding.Id,
            new DateOnly(2026, 3, 25),
            new DateOnly(2026, 3, 20),
            12.00m,
            false,
            "Q1"));

        // Act
        var result = await target.Backup.ImportJsonAsync(backupJson, BackupImportMode.Merge);

        // Assert
        result.Mode.Should().Be(BackupImportMode.Merge);
        result.PortfoliosImported.Should().Be(1);
        result.SecuritiesImported.Should().Be(1);
        result.SkippedCount.Should().BeGreaterThan(0);

        var portfolios = await target.Portfolios.GetPortfoliosAsync();
        portfolios.Select(p => p.Name).Should().BeEquivalentTo(["Core", "Income"]);

        var securities = await target.Securities.GetSecuritiesAsync();
        securities.Select(s => s.Symbol).Should().BeEquivalentTo(["SCHD", "O"]);

        var dividends = await target.Dividends.GetDividendsAsync(holdingId: targetHolding.Id);
        dividends.Should().ContainSingle();
    }

    [Fact]
    public async Task ImportJsonAsync_RollsBackAndLeavesDataIntact_OnInvalidJsonUnsupportedVersionOrBrokenReference()
    {
        // Arrange
        var ctx = await CreateContextAsync();
        await ctx.Portfolios.CreatePortfolioAsync(new CreatePortfolioRequest("Core", "", false));

        var unsupportedVersionJson = """
            {
              "schemaVersion": 99,
              "exportedUtc": "2026-04-01T12:00:00Z",
              "investmentTypes": [],
              "industryTypes": [],
              "sectorTypes": [],
              "portfolios": [],
              "accounts": [],
              "securities": [],
              "holdings": [],
              "dividendPayments": [],
              "marketBuys": [],
              "appSettings": []
            }
            """;

        var brokenReferenceJson = """
            {
              "schemaVersion": 1,
              "exportedUtc": "2026-04-01T12:00:00Z",
              "investmentTypes": [],
              "industryTypes": [],
              "sectorTypes": [],
              "portfolios": [{ "id": 1, "name": "P1", "description": "", "isModelled": false, "createdUtc": "2026-04-01T12:00:00Z" }],
              "accounts": [{ "id": 1, "portfolioId": 1, "name": "A1", "accountType": "Taxable", "createdUtc": "2026-04-01T12:00:00Z" }],
              "securities": [],
              "holdings": [{ "id": 1, "portfolioId": 1, "accountId": 1, "securityId": 999, "isDripEnabled": false }],
              "dividendPayments": [],
              "marketBuys": [],
              "appSettings": []
            }
            """;

        // Act & Assert
        var actInvalidJson = () => ctx.Backup.ImportJsonAsync("{ not-valid-json", BackupImportMode.Replace);
        await actInvalidJson.Should().ThrowAsync<InvalidDataException>();

        var actBadVersion = () => ctx.Backup.ImportJsonAsync(unsupportedVersionJson, BackupImportMode.Replace);
        await actBadVersion.Should().ThrowAsync<InvalidDataException>();

        var actBrokenRef = () => ctx.Backup.ImportJsonAsync(brokenReferenceJson, BackupImportMode.Replace);
        await actBrokenRef.Should().ThrowAsync<InvalidDataException>();

        var portfolios = await ctx.Portfolios.GetPortfoliosAsync();
        portfolios.Should().ContainSingle(p => p.Name == "Core");
    }
}
