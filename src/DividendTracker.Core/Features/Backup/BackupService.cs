using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Dapper;
using DividendTracker.Core.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace DividendTracker.Core.Features.Backup;

public sealed class BackupService : IBackupService
{
    private const int SupportedSchemaVersion = 1;
    private const string SecretApiKeySetting = "MarketData.ApiKey";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly TimeProvider _timeProvider;

    public BackupService(ISqliteConnectionFactory connectionFactory, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<string> ExportJsonAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionFactory
            .CreateOpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        await using var transaction = await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var investmentTypes = (await connection.QueryAsync<BackupLookupItemDto>(
            new CommandDefinition("SELECT Id, Name FROM InvestmentTypes ORDER BY Id ASC;", transaction: transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        var industryTypes = (await connection.QueryAsync<BackupLookupItemDto>(
            new CommandDefinition("SELECT Id, Name FROM IndustryTypes ORDER BY Id ASC;", transaction: transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        var sectorTypes = (await connection.QueryAsync<BackupLookupItemDto>(
            new CommandDefinition("SELECT Id, Name FROM SectorTypes ORDER BY Id ASC;", transaction: transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        var portfolioRows = await connection.QueryAsync<PortfolioRow>(
            new CommandDefinition(
                "SELECT Id, Name, Description, IsModelled, CreatedUtc FROM Portfolios ORDER BY Id ASC;",
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        var portfolios = portfolioRows
            .Select(r => new BackupPortfolioDto(
                r.Id,
                r.Name,
                r.Description,
                r.IsModelled != 0,
                ParseDateTimeOffset(r.CreatedUtc)))
            .ToList();

        var accountRows = await connection.QueryAsync<AccountRow>(
            new CommandDefinition(
                "SELECT Id, PortfolioId, Name, AccountType, CreatedUtc FROM Accounts ORDER BY Id ASC;",
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        var accounts = accountRows
            .Select(r => new BackupAccountDto(
                r.Id,
                r.PortfolioId,
                r.Name,
                r.AccountType,
                ParseDateTimeOffset(r.CreatedUtc)))
            .ToList();

        var securityRows = await connection.QueryAsync<SecurityRow>(
            new CommandDefinition(
                """
                SELECT Id, Symbol, Name, InvestmentTypeId, IndustryTypeId, SectorTypeId, LastPrice, LastPriceUpdatedUtc
                FROM Securities
                ORDER BY Id ASC;
                """,
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        var securities = securityRows
            .Select(r => new BackupSecurityDto(
                r.Id,
                r.Symbol,
                r.Name,
                r.InvestmentTypeId,
                r.IndustryTypeId,
                r.SectorTypeId,
                r.LastPrice,
                string.IsNullOrWhiteSpace(r.LastPriceUpdatedUtc) ? null : ParseDateTimeOffset(r.LastPriceUpdatedUtc)))
            .ToList();

        var holdingRows = await connection.QueryAsync<HoldingRow>(
            new CommandDefinition(
                "SELECT Id, PortfolioId, AccountId, SecurityId, IsDripEnabled FROM Holdings ORDER BY Id ASC;",
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        var holdings = holdingRows
            .Select(r => new BackupHoldingDto(
                r.Id,
                r.PortfolioId,
                r.AccountId,
                r.SecurityId,
                r.IsDripEnabled != 0))
            .ToList();

        var dividendRows = await connection.QueryAsync<DividendPaymentRow>(
            new CommandDefinition(
                """
                SELECT Id, HoldingId, PaymentDate, ExDividendDate, Amount, IsReinvested, Notes
                FROM DividendPayments
                ORDER BY Id ASC;
                """,
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        var dividends = dividendRows
            .Select(r => new BackupDividendPaymentDto(
                r.Id,
                r.HoldingId,
                ParseDateOnly(r.PaymentDate),
                string.IsNullOrWhiteSpace(r.ExDividendDate) ? null : ParseDateOnly(r.ExDividendDate),
                r.Amount,
                r.IsReinvested != 0,
                r.Notes))
            .ToList();

        var marketBuyRows = await connection.QueryAsync<MarketBuyRow>(
            new CommandDefinition(
                """
                SELECT Id, HoldingId, NumberOfShares, PricePerShare, PurchaseDate, IsDrip, DividendPaymentId
                FROM MarketBuys
                ORDER BY Id ASC;
                """,
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        var marketBuys = marketBuyRows
            .Select(r => new BackupMarketBuyDto(
                r.Id,
                r.HoldingId,
                r.NumberOfShares,
                r.PricePerShare,
                ParseDateOnly(r.PurchaseDate),
                r.IsDrip != 0,
                r.DividendPaymentId))
            .ToList();

        var settingRows = await connection.QueryAsync<AppSettingRow>(
            new CommandDefinition(
                """
                SELECT Key, Value, UpdatedUtc
                FROM AppSettings
                WHERE LOWER(Key) <> LOWER(@SecretKey)
                ORDER BY Key ASC;
                """,
                new { SecretKey = SecretApiKeySetting },
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        var settings = settingRows
            .Select(r => new BackupAppSettingDto(
                r.Key,
                r.Value,
                ParseDateTimeOffset(r.UpdatedUtc)))
            .ToList();

        var document = new BackupDocumentDto(
            SupportedSchemaVersion,
            _timeProvider.GetUtcNow(),
            investmentTypes,
            industryTypes,
            sectorTypes,
            portfolios,
            accounts,
            securities,
            holdings,
            dividends,
            marketBuys,
            settings);

        return JsonSerializer.Serialize(document, JsonOptions);
    }

    public async Task<BackupImportResultDto> ImportJsonAsync(
        string json,
        BackupImportMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported backup import mode.");
        }

        BackupDocumentDto document;
        try
        {
            document = JsonSerializer.Deserialize<BackupDocumentDto>(json, JsonOptions)
                ?? throw new InvalidDataException("Backup JSON payload is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Backup JSON payload is malformed.", ex);
        }

        ValidateDocument(document);

        await using var connection = await _connectionFactory
            .CreateOpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        await using var transaction = await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        if (mode == BackupImportMode.Replace)
        {
            await ClearUserDataAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }

        var investmentTypeMap = await ImportLookupTableAsync(
            connection,
            transaction,
            "InvestmentTypes",
            document.InvestmentTypes,
            mode,
            cancellationToken).ConfigureAwait(false);

        var industryTypeMap = await ImportLookupTableAsync(
            connection,
            transaction,
            "IndustryTypes",
            document.IndustryTypes,
            mode,
            cancellationToken).ConfigureAwait(false);

        var sectorTypeMap = await ImportLookupTableAsync(
            connection,
            transaction,
            "SectorTypes",
            document.SectorTypes,
            mode,
            cancellationToken).ConfigureAwait(false);

        int portfoliosImported = 0;
        int accountsImported = 0;
        int securitiesImported = 0;
        int holdingsImported = 0;
        int dividendsImported = 0;
        int marketBuysImported = 0;
        int settingsImported = 0;
        int skippedCount = 0;

        var portfolioMap = new Dictionary<long, long>();
        foreach (var portfolio in document.Portfolios)
        {
            if (mode == BackupImportMode.Merge)
            {
                var existingId = await connection.QuerySingleOrDefaultAsync<long?>(
                    new CommandDefinition(
                        "SELECT Id FROM Portfolios WHERE LOWER(Name) = LOWER(@Name) LIMIT 1;",
                        new { Name = portfolio.Name.Trim() },
                        transaction: transaction,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);

                if (existingId.HasValue)
                {
                    portfolioMap[portfolio.Id] = existingId.Value;
                    skippedCount++;
                    continue;
                }
            }

            var newId = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    INSERT INTO Portfolios (Name, Description, IsModelled, CreatedUtc)
                    VALUES (@Name, @Description, @IsModelled, @CreatedUtc);
                    SELECT last_insert_rowid();
                    """,
                    new
                    {
                        Name = portfolio.Name.Trim(),
                        Description = portfolio.Description ?? string.Empty,
                        IsModelled = portfolio.IsModelled ? 1 : 0,
                        CreatedUtc = portfolio.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            portfolioMap[portfolio.Id] = newId;
            portfoliosImported++;
        }

        var accountMap = new Dictionary<long, long>();
        foreach (var account in document.Accounts)
        {
            var mappedPortfolioId = portfolioMap[account.PortfolioId];

            if (mode == BackupImportMode.Merge)
            {
                var existingId = await connection.QuerySingleOrDefaultAsync<long?>(
                    new CommandDefinition(
                        "SELECT Id FROM Accounts WHERE PortfolioId = @PortfolioId AND LOWER(Name) = LOWER(@Name) LIMIT 1;",
                        new { PortfolioId = mappedPortfolioId, Name = account.Name.Trim() },
                        transaction: transaction,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);

                if (existingId.HasValue)
                {
                    accountMap[account.Id] = existingId.Value;
                    skippedCount++;
                    continue;
                }
            }

            var newId = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    INSERT INTO Accounts (PortfolioId, Name, AccountType, CreatedUtc)
                    VALUES (@PortfolioId, @Name, @AccountType, @CreatedUtc);
                    SELECT last_insert_rowid();
                    """,
                    new
                    {
                        PortfolioId = mappedPortfolioId,
                        Name = account.Name.Trim(),
                        AccountType = account.AccountType.Trim(),
                        CreatedUtc = account.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            accountMap[account.Id] = newId;
            accountsImported++;
        }

        var securityMap = new Dictionary<long, long>();
        foreach (var security in document.Securities)
        {
            var normalizedSymbol = security.Symbol.Trim().ToUpperInvariant();

            if (mode == BackupImportMode.Merge)
            {
                var existingId = await connection.QuerySingleOrDefaultAsync<long?>(
                    new CommandDefinition(
                        "SELECT Id FROM Securities WHERE UPPER(Symbol) = @Symbol LIMIT 1;",
                        new { Symbol = normalizedSymbol },
                        transaction: transaction,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);

                if (existingId.HasValue)
                {
                    securityMap[security.Id] = existingId.Value;
                    skippedCount++;
                    continue;
                }
            }

            var newId = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    INSERT INTO Securities (Symbol, Name, InvestmentTypeId, IndustryTypeId, SectorTypeId, LastPrice, LastPriceUpdatedUtc)
                    VALUES (@Symbol, @Name, @InvestmentTypeId, @IndustryTypeId, @SectorTypeId, @LastPrice, @LastPriceUpdatedUtc);
                    SELECT last_insert_rowid();
                    """,
                    new
                    {
                        Symbol = normalizedSymbol,
                        Name = security.Name.Trim(),
                        InvestmentTypeId = investmentTypeMap[security.InvestmentTypeId],
                        IndustryTypeId = industryTypeMap[security.IndustryTypeId],
                        SectorTypeId = sectorTypeMap[security.SectorTypeId],
                        LastPrice = security.LastPrice.ToString(CultureInfo.InvariantCulture),
                        LastPriceUpdatedUtc = security.LastPriceUpdatedUtc?.ToString("O", CultureInfo.InvariantCulture),
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            securityMap[security.Id] = newId;
            securitiesImported++;
        }

        var holdingMap = new Dictionary<long, long>();
        foreach (var holding in document.Holdings)
        {
            var mappedPortfolioId = portfolioMap[holding.PortfolioId];
            var mappedAccountId = accountMap[holding.AccountId];
            var mappedSecurityId = securityMap[holding.SecurityId];

            if (mode == BackupImportMode.Merge)
            {
                var existingId = await connection.QuerySingleOrDefaultAsync<long?>(
                    new CommandDefinition(
                        """
                        SELECT Id FROM Holdings
                        WHERE PortfolioId = @PortfolioId AND AccountId = @AccountId AND SecurityId = @SecurityId
                        LIMIT 1;
                        """,
                        new
                        {
                            PortfolioId = mappedPortfolioId,
                            AccountId = mappedAccountId,
                            SecurityId = mappedSecurityId,
                        },
                        transaction: transaction,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);

                if (existingId.HasValue)
                {
                    holdingMap[holding.Id] = existingId.Value;
                    skippedCount++;
                    continue;
                }
            }

            var newId = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    INSERT INTO Holdings (PortfolioId, AccountId, SecurityId, IsDripEnabled)
                    VALUES (@PortfolioId, @AccountId, @SecurityId, @IsDripEnabled);
                    SELECT last_insert_rowid();
                    """,
                    new
                    {
                        PortfolioId = mappedPortfolioId,
                        AccountId = mappedAccountId,
                        SecurityId = mappedSecurityId,
                        IsDripEnabled = holding.IsDripEnabled ? 1 : 0,
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            holdingMap[holding.Id] = newId;
            holdingsImported++;
        }

        var dividendMap = new Dictionary<long, long>();
        foreach (var dividend in document.DividendPayments)
        {
            var mappedHoldingId = holdingMap[dividend.HoldingId];
            var paymentDateText = dividend.PaymentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (mode == BackupImportMode.Merge)
            {
                var existingDividends = await connection.QueryAsync<ExistingDividendRow>(
                    new CommandDefinition(
                        "SELECT Id, Amount FROM DividendPayments WHERE HoldingId = @HoldingId AND PaymentDate = @PaymentDate;",
                        new { HoldingId = mappedHoldingId, PaymentDate = paymentDateText },
                        transaction: transaction,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);

                var match = existingDividends.FirstOrDefault(e => e.Amount == dividend.Amount);
                if (match is not null)
                {
                    dividendMap[dividend.Id] = match.Id;
                    skippedCount++;
                    continue;
                }
            }

            var newId = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    INSERT INTO DividendPayments (HoldingId, PaymentDate, ExDividendDate, Amount, IsReinvested, Notes)
                    VALUES (@HoldingId, @PaymentDate, @ExDividendDate, @Amount, @IsReinvested, @Notes);
                    SELECT last_insert_rowid();
                    """,
                    new
                    {
                        HoldingId = mappedHoldingId,
                        PaymentDate = paymentDateText,
                        ExDividendDate = dividend.ExDividendDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        Amount = dividend.Amount.ToString(CultureInfo.InvariantCulture),
                        IsReinvested = dividend.IsReinvested ? 1 : 0,
                        Notes = dividend.Notes ?? string.Empty,
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            dividendMap[dividend.Id] = newId;
            dividendsImported++;
        }

        foreach (var buy in document.MarketBuys)
        {
            var mappedHoldingId = holdingMap[buy.HoldingId];
            var purchaseDateText = buy.PurchaseDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var isDripInt = buy.IsDrip ? 1 : 0;

            if (mode == BackupImportMode.Merge)
            {
                var existingBuys = await connection.QueryAsync<ExistingMarketBuyRow>(
                    new CommandDefinition(
                        """
                        SELECT Id, NumberOfShares, PricePerShare
                        FROM MarketBuys
                        WHERE HoldingId = @HoldingId AND PurchaseDate = @PurchaseDate AND IsDrip = @IsDrip;
                        """,
                        new { HoldingId = mappedHoldingId, PurchaseDate = purchaseDateText, IsDrip = isDripInt },
                        transaction: transaction,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);

                if (existingBuys.Any(e => e.NumberOfShares == buy.NumberOfShares && e.PricePerShare == buy.PricePerShare))
                {
                    skippedCount++;
                    continue;
                }
            }

            long? mappedDividendId = buy.DividendPaymentId.HasValue
                ? dividendMap[buy.DividendPaymentId.Value]
                : null;

            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO MarketBuys (HoldingId, NumberOfShares, PricePerShare, PurchaseDate, IsDrip, DividendPaymentId)
                    VALUES (@HoldingId, @NumberOfShares, @PricePerShare, @PurchaseDate, @IsDrip, @DividendPaymentId);
                    """,
                    new
                    {
                        HoldingId = mappedHoldingId,
                        NumberOfShares = buy.NumberOfShares.ToString(CultureInfo.InvariantCulture),
                        PricePerShare = buy.PricePerShare.ToString(CultureInfo.InvariantCulture),
                        PurchaseDate = purchaseDateText,
                        IsDrip = isDripInt,
                        DividendPaymentId = mappedDividendId,
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            marketBuysImported++;
        }

        foreach (var setting in document.AppSettings)
        {
            if (string.IsNullOrWhiteSpace(setting.Key) ||
                string.Equals(setting.Key.Trim(), SecretApiKeySetting, StringComparison.OrdinalIgnoreCase))
            {
                skippedCount++;
                continue;
            }

            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO AppSettings (Key, Value, UpdatedUtc)
                    VALUES (@Key, @Value, @UpdatedUtc)
                    ON CONFLICT(Key) DO UPDATE SET
                        Value = excluded.Value,
                        UpdatedUtc = excluded.UpdatedUtc;
                    """,
                    new
                    {
                        Key = setting.Key.Trim(),
                        Value = setting.Value ?? string.Empty,
                        UpdatedUtc = setting.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture),
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            settingsImported++;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new BackupImportResultDto(
            mode,
            portfoliosImported,
            accountsImported,
            securitiesImported,
            holdingsImported,
            dividendsImported,
            marketBuysImported,
            settingsImported,
            skippedCount);
    }

    private static void ValidateDocument(BackupDocumentDto doc)
    {
        if (doc.SchemaVersion != SupportedSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported backup schema version '{doc.SchemaVersion}'. Expected version {SupportedSchemaVersion}.");
        }

        if (doc.InvestmentTypes is null ||
            doc.IndustryTypes is null ||
            doc.SectorTypes is null ||
            doc.Portfolios is null ||
            doc.Accounts is null ||
            doc.Securities is null ||
            doc.Holdings is null ||
            doc.DividendPayments is null ||
            doc.MarketBuys is null ||
            doc.AppSettings is null)
        {
            throw new InvalidDataException("Backup document is missing one or more required collections.");
        }

        var investmentTypeIds = CollectUniqueLookupIds(doc.InvestmentTypes, "InvestmentTypes");
        var industryTypeIds = CollectUniqueLookupIds(doc.IndustryTypes, "IndustryTypes");
        var sectorTypeIds = CollectUniqueLookupIds(doc.SectorTypes, "SectorTypes");

        var portfolioIds = new HashSet<long>();
        foreach (var portfolio in doc.Portfolios)
        {
            if (portfolio is null || string.IsNullOrWhiteSpace(portfolio.Name))
            {
                throw new InvalidDataException("Backup document contains a portfolio with a missing name.");
            }

            if (!portfolioIds.Add(portfolio.Id))
            {
                throw new InvalidDataException($"Backup document contains duplicate Portfolio Id {portfolio.Id}.");
            }
        }

        var accountPortfolioById = new Dictionary<long, long>();
        foreach (var account in doc.Accounts)
        {
            if (account is null || string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.AccountType))
            {
                throw new InvalidDataException("Backup document contains an account with a missing name or account type.");
            }

            if (!portfolioIds.Contains(account.PortfolioId))
            {
                throw new InvalidDataException($"Account '{account.Name}' references missing PortfolioId {account.PortfolioId}.");
            }

            if (!accountPortfolioById.TryAdd(account.Id, account.PortfolioId))
            {
                throw new InvalidDataException($"Backup document contains duplicate Account Id {account.Id}.");
            }
        }

        var securityIds = new HashSet<long>();
        var securitySymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var security in doc.Securities)
        {
            if (security is null || string.IsNullOrWhiteSpace(security.Symbol) || string.IsNullOrWhiteSpace(security.Name))
            {
                throw new InvalidDataException("Backup document contains a security with a missing symbol or name.");
            }

            if (!securityIds.Add(security.Id))
            {
                throw new InvalidDataException($"Backup document contains duplicate Security Id {security.Id}.");
            }

            if (!securitySymbols.Add(security.Symbol.Trim()))
            {
                throw new InvalidDataException($"Backup document contains duplicate Security symbol '{security.Symbol.Trim()}'.");
            }

            if (!investmentTypeIds.Contains(security.InvestmentTypeId) ||
                !industryTypeIds.Contains(security.IndustryTypeId) ||
                !sectorTypeIds.Contains(security.SectorTypeId))
            {
                throw new InvalidDataException($"Security '{security.Symbol}' references a missing lookup taxonomy ID.");
            }
        }

        var holdingIds = new HashSet<long>();
        foreach (var holding in doc.Holdings)
        {
            if (holding is null)
            {
                throw new InvalidDataException("Backup document contains a null holding entry.");
            }

            if (!holdingIds.Add(holding.Id))
            {
                throw new InvalidDataException($"Backup document contains duplicate Holding Id {holding.Id}.");
            }

            if (!portfolioIds.Contains(holding.PortfolioId) ||
                !accountPortfolioById.TryGetValue(holding.AccountId, out var accountPortfolioId) ||
                !securityIds.Contains(holding.SecurityId))
            {
                throw new InvalidDataException($"Holding {holding.Id} references a missing portfolio, account, or security ID.");
            }

            if (accountPortfolioId != holding.PortfolioId)
            {
                throw new InvalidDataException($"Holding {holding.Id} references Account {holding.AccountId}, which belongs to Portfolio {accountPortfolioId} instead of {holding.PortfolioId}.");
            }
        }

        var dividendIds = new HashSet<long>();
        foreach (var dividend in doc.DividendPayments)
        {
            if (dividend is null)
            {
                throw new InvalidDataException("Backup document contains a null dividend payment entry.");
            }

            if (!dividendIds.Add(dividend.Id))
            {
                throw new InvalidDataException($"Backup document contains duplicate DividendPayment Id {dividend.Id}.");
            }

            if (!holdingIds.Contains(dividend.HoldingId))
            {
                throw new InvalidDataException($"DividendPayment {dividend.Id} references missing HoldingId {dividend.HoldingId}.");
            }
        }

        foreach (var buy in doc.MarketBuys)
        {
            if (buy is null)
            {
                throw new InvalidDataException("Backup document contains a null market buy entry.");
            }

            if (!holdingIds.Contains(buy.HoldingId))
            {
                throw new InvalidDataException($"MarketBuy {buy.Id} references missing HoldingId {buy.HoldingId}.");
            }

            if (buy.DividendPaymentId.HasValue && !dividendIds.Contains(buy.DividendPaymentId.Value))
            {
                throw new InvalidDataException($"MarketBuy {buy.Id} references missing DividendPaymentId {buy.DividendPaymentId.Value}.");
            }
        }

        foreach (var setting in doc.AppSettings)
        {
            if (setting is null)
            {
                throw new InvalidDataException("Backup document contains a null setting entry.");
            }
        }
    }

    private static HashSet<long> CollectUniqueLookupIds(IReadOnlyList<BackupLookupItemDto> items, string tableName)
    {
        var ids = new HashSet<long>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Name))
            {
                throw new InvalidDataException($"Backup document contains a {tableName} entry with a missing name.");
            }

            if (!ids.Add(item.Id))
            {
                throw new InvalidDataException($"Backup document contains duplicate {tableName} Id {item.Id}.");
            }

            if (!names.Add(item.Name.Trim()))
            {
                throw new InvalidDataException($"Backup document contains duplicate {tableName} name '{item.Name.Trim()}'.");
            }
        }

        return ids;
    }

    private static async Task ClearUserDataAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        const string clearSql = """
            DELETE FROM MarketBuys;
            DELETE FROM DividendPayments;
            DELETE FROM Holdings;
            DELETE FROM Securities;
            DELETE FROM Accounts;
            DELETE FROM Portfolios;
            DELETE FROM InvestmentTypes;
            DELETE FROM IndustryTypes;
            DELETE FROM SectorTypes;
            DELETE FROM AppSettings WHERE LOWER(Key) <> LOWER(@SecretKey);
            """;

        await connection.ExecuteAsync(
            new CommandDefinition(
                clearSql,
                new { SecretKey = SecretApiKeySetting },
                transaction: transaction,
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private static async Task<Dictionary<long, long>> ImportLookupTableAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        string tableName,
        IReadOnlyList<BackupLookupItemDto> items,
        BackupImportMode mode,
        CancellationToken cancellationToken)
    {
        var selectSql = tableName switch
        {
            "InvestmentTypes" => "SELECT Id FROM InvestmentTypes WHERE LOWER(Name) = LOWER(@Name) LIMIT 1;",
            "IndustryTypes" => "SELECT Id FROM IndustryTypes WHERE LOWER(Name) = LOWER(@Name) LIMIT 1;",
            "SectorTypes" => "SELECT Id FROM SectorTypes WHERE LOWER(Name) = LOWER(@Name) LIMIT 1;",
            _ => throw new ArgumentOutOfRangeException(nameof(tableName), tableName, "Unsupported lookup table."),
        };

        var insertSql = tableName switch
        {
            "InvestmentTypes" => "INSERT INTO InvestmentTypes (Name) VALUES (@Name); SELECT last_insert_rowid();",
            "IndustryTypes" => "INSERT INTO IndustryTypes (Name) VALUES (@Name); SELECT last_insert_rowid();",
            "SectorTypes" => "INSERT INTO SectorTypes (Name) VALUES (@Name); SELECT last_insert_rowid();",
            _ => throw new ArgumentOutOfRangeException(nameof(tableName), tableName, "Unsupported lookup table."),
        };

        var map = new Dictionary<long, long>();
        foreach (var item in items)
        {
            var trimmedName = item.Name.Trim();

            if (mode == BackupImportMode.Merge)
            {
                var existingId = await connection.QuerySingleOrDefaultAsync<long?>(
                    new CommandDefinition(
                        selectSql,
                        new { Name = trimmedName },
                        transaction: transaction,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);

                if (existingId.HasValue)
                {
                    map[item.Id] = existingId.Value;
                    continue;
                }
            }

            var newId = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    insertSql,
                    new { Name = trimmedName },
                    transaction: transaction,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            map[item.Id] = newId;
        }

        return map;
    }

    private static DateTimeOffset ParseDateTimeOffset(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static DateOnly ParseDateOnly(string value) =>
        DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record PortfolioRow(long Id, string Name, string Description, long IsModelled, string CreatedUtc);
    private sealed record AccountRow(long Id, long PortfolioId, string Name, string AccountType, string CreatedUtc);
    private sealed record SecurityRow(long Id, string Symbol, string Name, long InvestmentTypeId, long IndustryTypeId, long SectorTypeId, decimal LastPrice, string? LastPriceUpdatedUtc);
    private sealed record HoldingRow(long Id, long PortfolioId, long AccountId, long SecurityId, long IsDripEnabled);
    private sealed record DividendPaymentRow(long Id, long HoldingId, string PaymentDate, string? ExDividendDate, decimal Amount, long IsReinvested, string Notes);
    private sealed record MarketBuyRow(long Id, long HoldingId, decimal NumberOfShares, decimal PricePerShare, string PurchaseDate, long IsDrip, long? DividendPaymentId);
    private sealed record AppSettingRow(string Key, string Value, string UpdatedUtc);
    private sealed record ExistingDividendRow(long Id, decimal Amount);
    private sealed record ExistingMarketBuyRow(long Id, decimal NumberOfShares, decimal PricePerShare);
}
