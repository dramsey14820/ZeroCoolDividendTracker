namespace DividendTracker.Core.Features.Backup;

public interface IBackupService
{
    Task<string> ExportJsonAsync(CancellationToken cancellationToken = default);

    Task<BackupImportResultDto> ImportJsonAsync(
        string json,
        BackupImportMode mode,
        CancellationToken cancellationToken = default);
}
