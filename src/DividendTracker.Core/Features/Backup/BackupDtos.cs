namespace DividendTracker.Core.Features.Backup;

public enum BackupImportMode
{
    Merge = 0,
    Replace = 1,
}

public sealed record BackupLookupItemDto(long Id, string Name);

public sealed record BackupPortfolioDto(
    long Id,
    string Name,
    string Description,
    bool IsModelled,
    DateTimeOffset CreatedUtc);

public sealed record BackupAccountDto(
    long Id,
    long PortfolioId,
    string Name,
    string AccountType,
    DateTimeOffset CreatedUtc);

public sealed record BackupSecurityDto(
    long Id,
    string Symbol,
    string Name,
    long InvestmentTypeId,
    long IndustryTypeId,
    long SectorTypeId,
    decimal LastPrice,
    DateTimeOffset? LastPriceUpdatedUtc);

public sealed record BackupHoldingDto(
    long Id,
    long PortfolioId,
    long AccountId,
    long SecurityId,
    bool IsDripEnabled);

public sealed record BackupDividendPaymentDto(
    long Id,
    long HoldingId,
    DateOnly PaymentDate,
    DateOnly? ExDividendDate,
    decimal Amount,
    bool IsReinvested,
    string Notes);

public sealed record BackupMarketBuyDto(
    long Id,
    long HoldingId,
    decimal NumberOfShares,
    decimal PricePerShare,
    DateOnly PurchaseDate,
    bool IsDrip,
    long? DividendPaymentId);

public sealed record BackupAppSettingDto(
    string Key,
    string Value,
    DateTimeOffset UpdatedUtc);

public sealed record BackupDocumentDto(
    int SchemaVersion,
    DateTimeOffset ExportedUtc,
    IReadOnlyList<BackupLookupItemDto> InvestmentTypes,
    IReadOnlyList<BackupLookupItemDto> IndustryTypes,
    IReadOnlyList<BackupLookupItemDto> SectorTypes,
    IReadOnlyList<BackupPortfolioDto> Portfolios,
    IReadOnlyList<BackupAccountDto> Accounts,
    IReadOnlyList<BackupSecurityDto> Securities,
    IReadOnlyList<BackupHoldingDto> Holdings,
    IReadOnlyList<BackupDividendPaymentDto> DividendPayments,
    IReadOnlyList<BackupMarketBuyDto> MarketBuys,
    IReadOnlyList<BackupAppSettingDto> AppSettings);

public sealed record BackupImportResultDto(
    BackupImportMode Mode,
    int PortfoliosImported,
    int AccountsImported,
    int SecuritiesImported,
    int HoldingsImported,
    int DividendPaymentsImported,
    int MarketBuysImported,
    int SettingsImported,
    int SkippedCount);
